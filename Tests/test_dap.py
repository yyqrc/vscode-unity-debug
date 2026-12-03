"""Run with python Tests/test_dap.py -v after building UnityDebug in Release.

Set UNITY_DEBUG_TEST_MONO to a Mono for Windows mono.exe with lib/mono/4.5/mcs.exe.
Set UNITY_DEBUG_TEST_LEGACY_MONO to a protocol 2.1 mono.exe with lib/mono/2.0/gmcs.exe
to also exercise breakpoint binding on that protocol. No Unity Editor is launched.
"""

from collections import Counter, deque
import hashlib
import io
import json
import os
from pathlib import Path
from queue import Empty, Queue
import shutil
import socket
import struct
import subprocess
import tempfile
import time
import unittest
import xml.etree.ElementTree as ET
from threading import Thread


ADAPTER = Path(__file__).resolve().parents[1] / "bin" / "UnityDebug.exe"
INITIALIZE = ("initialize", {"adapterID": "unity-legacy", "pathFormat": "path"})
LOG_NAME = "UnityDebug-log.txt"
LEGACY_MONO = os.getenv("UNITY_DEBUG_TEST_LEGACY_MONO")
MONO = os.getenv("UNITY_DEBUG_TEST_MONO")
EDITOR_MDB = Path(os.getenv("UNITY_DEBUG_TEST_EDITOR_MDB",
                           "G:/COD/Client/Library/ScriptAssemblies/Assembly-CSharp-Editor.dll.mdb"))


def encode_request(seq, command, arguments):
    body = json.dumps({
        "type": "request", "seq": seq, "command": command, "arguments": arguments,
    }).encode("utf-8")
    return f"Content-Length: {len(body)}\r\n\r\n".encode("ascii") + body


def read_message(stream):
    header = stream.readline()
    if not header:
        return None
    if not header.startswith(b"Content-Length: ") or stream.readline() != b"\r\n":
        raise ValueError(f"Invalid DAP header: {header!r}")
    length = int(header.removeprefix(b"Content-Length: "))
    body = stream.read(length)
    if len(body) != length:
        raise EOFError("Truncated DAP frame")
    return json.loads(body)


def read_in_background(read):
    items = Queue()

    def read_all():
        try:
            while item := read():
                items.put(item)
            items.put(EOFError("Process closed its output"))
        except Exception as error:
            items.put(error)

    thread = Thread(target=read_all, daemon=True)
    thread.start()
    return items, thread


def receive(items):
    item = items.get(timeout=15)
    if isinstance(item, Exception):
        raise item
    return item


class LiveDap:
    def __init__(self, test, process):
        self.test = test
        self.process = process
        self.messages, self.reader = read_in_background(lambda: read_message(process.stdout))
        self.events = deque()
        self.seq = 0

    def request(self, command, arguments):
        self.seq += 1
        self.process.stdin.write(encode_request(self.seq, command, arguments))
        self.process.stdin.flush()
        while True:
            message = receive(self.messages)
            if message["type"] == "response":
                self.test.assertEqual(self.seq, message["request_seq"], message)
                return message
            self.events.append(message)

    def success(self, command, arguments):
        response = self.request(command, arguments)
        self.test.assertTrue(response["success"], response)
        return response.get("body")

    def event(self, name):
        seen = deque(maxlen=8)
        while True:
            try:
                item = self.events.popleft() if self.events else receive(self.messages)
            except Empty:
                self.test.fail(f"No DAP {name!r} event. Last events: {list(seen)!r}")
            self.test.assertEqual("event", item["type"], item)
            if item.get("event") == name:
                return item["body"]
            seen.append(item)


class DapTests(unittest.TestCase):
    def setUp(self):
        self.assertTrue(ADAPTER.is_file(), f"Build Release first: {ADAPTER}")
        temporary_directory = tempfile.TemporaryDirectory(prefix="unity-debug-tests-")
        self.addCleanup(temporary_directory.cleanup)
        self.root = Path(temporary_directory.name)
        self.log_directory = self.root / "configured-log"
        self.env = {
            **os.environ,
            "TEMP": str(self.root),
            "TMP": str(self.root),
            "UNITY_DEBUG_LOG_DIR": str(self.log_directory),
        }
        self.env.pop("UNITY_DEBUG_DIAG", None)
        self.env.pop("UNITY_DEBUG_LEGACY_TYPELOAD", None)
        self.env.pop("UNITY_DEBUG_DISABLE_PIPELINING", None)

    def run_dap(self, *requests):
        # communicate closes stdin. It also enforces an exit deadline and
        # collects every frame, including delayed duplicate responses.
        result = subprocess.run(
            [str(ADAPTER)], capture_output=True,
            input=b"".join(encode_request(seq, *request)
                           for seq, request in enumerate(requests, 1)),
            cwd=ADAPTER.parent, env=self.env, timeout=15,
        )
        self.assertEqual(0, result.returncode, result.stderr.decode(errors="replace"))
        self.assertEqual(b"", result.stderr)
        stream = io.BytesIO(result.stdout)
        messages = list(iter(lambda: read_message(stream), None))
        responses = [message for message in messages if message["type"] == "response"]
        self.assertEqual(
            Counter(range(1, len(requests) + 1)),
            Counter(response["request_seq"] for response in responses),
            responses,
        )
        responses.sort(key=lambda response: response["request_seq"])
        self.assertEqual([r[0] for r in requests], [r["command"] for r in responses])
        return responses, messages

    def assert_error(self, response, code, message):
        self.assertFalse(response["success"], response)
        self.assertEqual(code, response["body"]["error"]["id"], response)
        self.assertIn(message, response["message"])

    def test_initialize_and_eof(self):
        (response,), messages = self.run_dap(INITIALIZE)
        self.assertTrue(response["body"]["supportsSetVariable"])
        self.assertIn("initialized", [message.get("event") for message in messages])
        log = (self.log_directory / LOG_NAME).read_text(encoding="utf-8")
        self.assertIn("Disconnected debugger: DAP input closed", log)
        self.assertIn("Session Terminated", log)

    def test_disconnect_is_idempotent(self):
        responses, _ = self.run_dap(INITIALIZE, ("disconnect", {}))
        self.assertTrue(responses[-1]["success"])
        log = (self.log_directory / LOG_NAME).read_text(encoding="utf-8")
        self.assertEqual(1, log.count("Disconnected debugger:"))
        self.assertIn("Disconnected debugger: DAP disconnect", log)
        self.assertIn("Session Terminated", log)

    def test_invalid_frame(self):
        responses, _ = self.run_dap(INITIALIZE, ("scopes", {"frameId": 99999}), INITIALIZE)
        self.assert_error(responses[1], 1020, "Invalid stack frame")
        self.assertTrue(responses[2]["success"])

    def test_set_variable_validation_and_missing_reference(self):
        arguments = {"variablesReference": 99999, "name": "text"}
        cases = [
            ({"name": "text", "value": "x"}, 3009, "setVariable: property 'variablesReference'"),
            ({"variablesReference": 99999, "value": "x"}, 3016, "property 'name'"),
            ({**arguments, "name": "", "value": "x"}, 3016, "property 'name'"),
            ({**arguments, "name": {}, "value": "x"}, 3016, "property 'name'"),
            (arguments, 3016, "property 'value'"),
            *[({**arguments, "value": value}, 3016, "property 'value'")
              for value in (None, False, 42, [], {})],
            *[({**arguments, "value": value}, 3016, "not found")
              for value in ("", "  spaced  ", "x")],
        ]
        requests = [("setVariable", args) for args, _, _ in cases]
        responses, _ = self.run_dap(INITIALIZE, *requests, INITIALIZE)
        for response, (args, code, message) in zip(responses[1:-1], cases):
            with self.subTest(arguments=args):
                self.assert_error(response, code, message)
        self.assertTrue(responses[-1]["success"])

    def test_uppercase_source_and_one_response_to_breakpoint_failure(self):
        source = {"path": str(self.root / "Script.CS")}
        arguments = {"source": source, "sourceModified": False}
        responses, _ = self.run_dap(
            INITIALIZE,
            ("setBreakpoints", {**arguments, "breakpoints": [{"line": 10}]}),
            ("setBreakpoints", {**arguments, "breakpoints": [{"line": 0}, {"line": 11}]}),
            ("setBreakpoints", {**arguments, "breakpoints": [{"line": 12}]}),
        )
        self.assertEqual(10, responses[1]["body"]["breakpoints"][0]["line"])
        self.assertTrue(responses[1]["body"]["breakpoints"][0]["verified"])
        self.assert_error(responses[2], 3011, "setBreakpoints:")
        self.assertEqual(12, responses[3]["body"]["breakpoints"][0]["line"])

    def test_execution_commands_without_stopped_target(self):
        commands = ("continue", "next", "stepIn", "stepOut")
        responses, messages = self.run_dap(
            INITIALIZE, *((command, {"threadId": 1}) for command in commands),
        )
        for response, command in zip(responses[1:], commands):
            self.assert_error(response, 3015, f"{command}: target is not stopped")
        self.assertNotIn("continued", [message.get("event") for message in messages])

    def test_log_locations_leave_installation_unchanged(self):
        def snapshot():
            return {p.name: hashlib.sha256(p.read_bytes()).digest()
                    for p in ADAPTER.parent.iterdir() if p.is_file()}

        before = snapshot()
        self.run_dap(INITIALIZE)
        self.assertTrue((self.log_directory / LOG_NAME).is_file())
        del self.env["UNITY_DEBUG_LOG_DIR"]
        self.run_dap(INITIALIZE)
        log = self.root / "unity-legacy-debug" / LOG_NAME
        self.assertIn("Session Terminated", log.read_text(encoding="utf-8"))
        after = snapshot()
        changed = sorted(name for name in before.keys() | after.keys()
                         if before.get(name) != after.get(name))
        self.assertEqual([], changed)

    def test_unusable_log_directory(self):
        self.log_directory.write_text("regular file", encoding="utf-8")
        (response,), _ = self.run_dap(INITIALIZE)
        self.assertTrue(response["success"])
        self.assertEqual("regular file", self.log_directory.read_text(encoding="utf-8"))

    def test_diagnostic_logging_is_opt_in(self):
        for setting, enabled in ((None, False), ("0", False), ("1", True), ("TrUe", True)):
            with self.subTest(setting=setting):
                self.env["UNITY_DEBUG_LOG_DIR"] = str(self.root / str(setting))
                if setting is not None:
                    self.env["UNITY_DEBUG_DIAG"] = setting
                self.run_dap(INITIALIZE)
                log_path = Path(self.env["UNITY_DEBUG_LOG_DIR"]) / LOG_NAME
                log = log_path.read_text(encoding="utf-8")
                self.assertEqual(enabled, "[DIAG] >>> DAP request 'initialize'" in log)
                self.assertEqual(enabled, "[DIAG]     args:" in log)
                self.assertEqual(enabled, "[DIAG] <<< DAP request 'initialize'" in log)
                if not enabled:
                    self.assertNotIn("[DIAG]", log)
                self.assertIn("Session Terminated", log)

    def test_release_runtime_configuration(self):
        config = ET.parse(ADAPTER.with_suffix(".exe.config"))
        runtime = config.find("startup/supportedRuntime")
        self.assertEqual("v4.0", runtime.get("version"))
        self.assertEqual(".NETFramework,Version=v4.8", runtime.get("sku"))

    def test_missing_editor_does_not_scan_players(self):
        responses, _ = self.run_dap(INITIALIZE, ("attach", {"name": "Unity Editor (2147483647)"}))
        self.assert_error(responses[1], 8001, "Could not find target name")
        log = (self.log_directory / LOG_NAME).read_text(encoding="utf-8")
        self.assertNotIn("Known size of available Players", log)

    def start_process(self, argv, *, stderr=None):
        process = subprocess.Popen(
            argv, cwd=self.root, env=self.env, stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=stderr,
        )

        def close():
            if process.poll() is None:
                process.kill()
            process.wait(timeout=5)
            for stream in (process.stdin, process.stdout, process.stderr):
                if stream is not None:
                    stream.close()

        self.addCleanup(close)
        return process

    def start_mono(self, mono, *, legacy=False, suspend=False, args=(), delayed=False, symbols=True, pipeline=False):
        mono = Path(mono).resolve(strict=True)
        compiler = mono.parent.parent / ("lib/mono/2.0/gmcs.exe" if legacy else "lib/mono/4.5/mcs.exe")
        source = self.root / "MonoTarget.CS"
        shutil.copyfile(Path(__file__).with_name("MonoTarget.cs"), source)
        target_exe = self.root / "MonoTarget.exe"
        inputs = [str(source)]
        if pipeline:
            frames = self.root / "PipelineFrames.CS"
            frames.write_text("#define PIPELINE_FRAMES\n" + source.read_text(encoding="utf-8"), encoding="utf-8")
            inputs.extend(("-define:PIPELINE_MODE", str(frames)))
        subprocess.run([str(mono), str(compiler), "-debug", f"-out:{target_exe}", *inputs],
                       check=True, capture_output=True, timeout=20, env=self.env)
        if not symbols:
            target_exe.with_suffix(".exe.mdb").unlink()
        if delayed:
            delayed_source = self.root / "DelayedTarget.cs"
            shutil.copyfile(source, delayed_source)
            plugin = self.root / "DelayedTarget.exe"
            subprocess.run([str(mono), str(compiler), "-debug", "-define:DELAYED_ASSEMBLY",
                            f"-out:{plugin}", str(delayed_source)],
                           check=True, capture_output=True, timeout=20, env=self.env)
            args = (*args, str(plugin))
        locator_exe = self.root / "Unity.exe"
        shutil.copyfile(target_exe, locator_exe)
        for _ in range(10):
            locator = self.start_process([str(locator_exe), "locator"])
            port = 56000 + locator.pid % 1000
            with socket.socket() as probe:
                probe.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
                try:
                    probe.bind(("127.0.0.1", port))
                except OSError:
                    locator.stdin.close()
                    locator.wait(timeout=5)
                    continue
            break
        else:
            self.fail("Could not allocate a free test port using the Unity PID rule")

        attach_mode = "defer=y" if legacy else "server=y"
        suspend_flag = "y" if suspend else "n"
        target = self.start_process([
            str(mono), "--debug",
            f"--debugger-agent=transport=dt_socket,{attach_mode},suspend={suspend_flag},address=127.0.0.1:{port}",
            str(target_exe), *args,
        ])
        self.assert_test_mono_listener(target, port)
        output, _ = read_in_background(target.stdout.readline)
        return locator, target, output, source

    def assert_test_mono_listener(self, target, port):
        # The adapter connects by port after finding the locator. Check the
        # listener PID so a concurrent Editor can never become the test target.
        deadline = time.monotonic() + 10
        while time.monotonic() < deadline:
            self.assertIsNone(target.poll(), f"Test Mono exited before listening on {port}")
            sockets = subprocess.check_output(["netstat.exe", "-ano", "-p", "tcp"],
                                              encoding="ascii", errors="replace", timeout=5)
            for line in sockets.splitlines():
                entry = line.split()
                if len(entry) == 5 and entry[1] == f"127.0.0.1:{port}" and entry[2].endswith(":0"):
                    self.assertEqual(target.pid, int(entry[-1]), "Test port belongs to a different process")
                    return
            time.sleep(0.02)
        self.fail(f"Test Mono PID {target.pid} did not listen on {port}")

    @staticmethod
    def source_breakpoint(source, marker):
        line = next(i for i, text in enumerate(source.read_text().splitlines(), 1) if marker in text)
        return {"source": {"path": str(source)}, "sourceModified": False,
                "breakpoints": [{"line": line}]}

    def wait_for_log(self, *needles):
        log_file = self.log_directory / LOG_NAME
        deadline = time.monotonic() + 15
        while True:
            log = log_file.read_text(encoding="utf-8") if log_file.exists() else ""
            if all(needle in log for needle in needles):
                return log
            self.assertLess(time.monotonic(), deadline, f"Waiting for {needles!r}\n{log[-4000:]}")
            time.sleep(0.02)

    def legacy_target(self, *, delayed=False, symbols=True, hide_paths=False):
        locator, target, output, source = self.start_mono(
            LEGACY_MONO, legacy=True, args=("type-load",), delayed=delayed, symbols=symbols,
        )
        self.assertEqual("ready", receive(output).decode("utf-8-sig").strip())

        def invoke(name):
            target.stdin.write((name + "\n").encode())
            target.stdin.flush()

        if hide_paths:
            invoke("AlreadyLoadedType")
            self.assertEqual(b"already loaded", receive(output).strip())
            self.assertEqual(b"AlreadyLoadedType complete", receive(output).strip())
            # The VM retains this image and its symbols. The debugger sees the
            # original Location but cannot open either file, as on a remote player.
            for name in ("MonoTarget.exe", "MonoTarget.exe.mdb"):
                path = self.root / name
                path.rename(path.with_suffix(path.suffix + ".hidden"))

        dap = LiveDap(self, self.start_process([str(ADAPTER)]))
        dap.success(*INITIALIZE)
        dap.success("attach", {"name": f"Unity Editor ({locator.pid})"})
        if "UNITY_DEBUG_DIAG" in self.env:
            self.wait_for_log("vmVersion=2.1,", "[DIAG] EventHandler: loop started")
        return dap, invoke, output, source

    @unittest.skipUnless(LEGACY_MONO, "Set UNITY_DEBUG_TEST_LEGACY_MONO for SDB 2.1")
    def test_live_mono_21_legacy_typeload_override(self):
        self.env["UNITY_DEBUG_DIAG"] = "1"
        self.env["UNITY_DEBUG_LEGACY_TYPELOAD"] = "1"
        dap, invoke, output, source = self.legacy_target()
        invoke("AlreadyLoadedType")
        self.assertEqual(b"already loaded", receive(output).strip())
        self.assertEqual(b"AlreadyLoadedType complete", receive(output).strip())

        for name, marker, status, expected in (
            ("AlreadyLoadedType", "// Already-loaded breakpoint", "Bound", b"already loaded"),
            ("PendingType", "// Pending breakpoint", "NotBound", b"first invocation"),
        ):
            source_args = self.source_breakpoint(source, marker)
            line = source_args["breakpoints"][0]["line"]
            dap.success("setBreakpoints", source_args)
            self.wait_for_log(f"[DIAG] Breakpoint {source}:{line}: {status}")
            invoke(name)
            stopped = dap.event("stopped")
            self.assertEqual("breakpoint", stopped["reason"])
            stack = dap.success("stackTrace", {"threadId": stopped["threadId"]})["stackFrames"]
            self.assertIn(name + ".Run", stack[0]["name"])
            dap.success("setBreakpoints", {**source_args, "breakpoints": []})
            dap.success("continue", {"threadId": stopped["threadId"]})
            self.assertEqual(expected, receive(output).strip())
            self.assertEqual((name + " complete").encode(), receive(output).strip())
        log = self.wait_for_log("Legacy TypeLoad enabled: UNITY_DEBUG_LEGACY_TYPELOAD is enabled",
                                "HandleEventSet: type=TypeLoad")
        self.assertEqual(1, log.count("Legacy TypeLoad enabled:"))

    @unittest.skipUnless(LEGACY_MONO, "Set UNITY_DEBUG_TEST_LEGACY_MONO for SDB 2.1")
    def test_live_mono_21_local_symbols_without_typeload(self):
        self.env["UNITY_DEBUG_DIAG"] = "1"
        dap, invoke, output, source = self.legacy_target(delayed=True)
        invoke("AlreadyLoadedType")
        self.assertEqual(b"already loaded", receive(output).strip())
        self.assertEqual(b"AlreadyLoadedType complete", receive(output).strip())

        delayed = self.root / "DelayedTarget.cs"
        for name, marker, method, expected, status in (
            ("AlreadyLoadedType", "Already-loaded breakpoint", "AlreadyLoadedType.Run", [b"already loaded"], "Bound"),
            ("PendingType", "Pending breakpoint", "PendingType.Run", [b"first invocation"], "Bound"),
            ("OuterType+Middle+Nested", "Nested breakpoint", "Nested.Run", [b"nested"], "Bound"),
            ("GenericType`1", "Generic breakpoint", ".Run", [b"Int32"], "Bound"),
            ("GeneratedType", "Lambda breakpoint", "GeneratedType.Run.AnonymousMethod", [b"lambda", b"73"], "Bound"),
            ("GeneratedType", "Iterator breakpoint", "GeneratedType.Iterate", [b"lambda", b"73"], "Bound"),
            ("delayed", "Delayed assembly breakpoint", "DelayedTarget.Run", [b"delayed"], "NotBound"),
        ):
            file = delayed if name == "delayed" else source
            source_args = self.source_breakpoint(file, marker)
            line = source_args["breakpoints"][0]["line"]
            dap.success("setBreakpoints", source_args)
            self.wait_for_log(f"[DIAG] Breakpoint {file}:{line}: {status}")
            invoke(name)
            self.assert_stopped_at(dap, "breakpoint", method, line, file)
            if name == "delayed":
                # Keep the request installed through AppDomainUnload and load the same assembly again.
                self.assertEqual(expected, [receive(output).strip() for _ in expected])
                self.assertEqual(b"delayed complete", receive(output).strip())
                invoke(name)
                self.assert_stopped_at(dap, "breakpoint", method, line, file)
            self.assertEqual(expected, [receive(output).strip() for _ in expected])
            self.assertEqual((name + " complete").encode(), receive(output).strip())
            dap.success("setBreakpoints", {**source_args, "breakpoints": []})

        functions = {"breakpoints": [{"name": "PendingType.Run()"}, {"name": "DelayedTarget.Run()"}]}
        self.assertTrue(all(bp["verified"] for bp in dap.success("setFunctionBreakpoints", functions)["breakpoints"]))
        self.wait_for_log("Function breakpoint PendingType.Run(): Bound",
                          "Function breakpoint DelayedTarget.Run(): NotBound")
        for command, method, expected in (
            ("PendingType", "PendingType.Run", b"first invocation"),
            ("delayed", "DelayedTarget.Run", b"delayed"),
        ):
            invoke(command)
            self.assert_stopped_at(dap, "breakpoint", method)
            self.assertEqual(expected, receive(output).strip())
            self.assertEqual((command + " complete").encode(), receive(output).strip())
        dap.success("setFunctionBreakpoints", {"breakpoints": []})

        dap.success("setExceptionBreakpoints", {"exceptionOptions": [
            {"breakMode": "always", "path": [{"names": ["DelayedException"]}]}
        ]})
        self.wait_for_log("Catchpoint DelayedException: NotBound")
        for _ in range(2):
            invoke("delayed-exception")
            self.assert_stopped_at(dap, "exception", "DelayedTarget.Throw")
            self.assertEqual(b"delayed caught", receive(output).strip())
            self.assertEqual(b"delayed-exception complete", receive(output).strip())

        log = self.wait_for_log("HandleEventSet: type=AppDomainUnload")
        unexpected = [line for line in log.splitlines() if any(marker in line for marker in (
            "HandleEventSet: type=TypeLoad", "Legacy TypeLoad enabled:", "EventHandler: exception:",
        ))]
        self.assertFalse(unexpected, unexpected[:10])

    def assert_stopped_at(self, dap, reason, method, line=None, file=None):
        stopped = dap.event("stopped")
        self.assertEqual(reason, stopped["reason"], stopped)
        thread_args = {"threadId": stopped["threadId"]}
        stack = dap.success("stackTrace", thread_args)["stackFrames"]
        self.assertIn(method, stack[0]["name"])
        if line is not None:
            self.assertEqual(line, stack[0]["line"])
            self.assertEqual(file, Path(stack[0]["source"]["path"]))
        dap.success("continue", thread_args)

    @unittest.skipUnless(LEGACY_MONO, "Set UNITY_DEBUG_TEST_LEGACY_MONO for SDB 2.1")
    def test_live_mono_21_missing_symbols_fallback_once(self):
        dap, invoke, output, source = self.legacy_target(symbols=False)
        for marker in ("Pending breakpoint", "Already-loaded breakpoint"):
            dap.success("setBreakpoints", self.source_breakpoint(source, marker))
        invoke("PendingType")
        self.assertEqual(b"first invocation", receive(output).strip())
        self.assertEqual(b"PendingType complete", receive(output).strip())
        log = self.wait_for_log("Legacy TypeLoad enabled: local Mono symbols could not resolve MonoTarget.CS")
        self.assertEqual(1, log.count("Legacy TypeLoad enabled:"))
        self.assertNotIn("[DIAG]", log)

    @unittest.skipUnless(LEGACY_MONO, "Set UNITY_DEBUG_TEST_LEGACY_MONO for SDB 2.1")
    def test_live_mono_21_unavailable_assembly_path_falls_back_and_binds(self):
        self.env["UNITY_DEBUG_DIAG"] = "1"
        dap, invoke, output, source = self.legacy_target(hide_paths=True)
        for name, marker in (("AlreadyLoadedType", "Already-loaded breakpoint"),
                             ("PendingType", "Pending breakpoint")):
            source_args = self.source_breakpoint(source, marker)
            line = source_args["breakpoints"][0]["line"]
            dap.success("setBreakpoints", source_args)
            self.wait_for_log(f"[DIAG] Breakpoint {source}:{line}:")
            invoke(name)
            self.assert_stopped_at(dap, "breakpoint", name + ".Run", line, source)
            receive(output)
            self.assertEqual((name + " complete").encode(), receive(output).strip())
        log = self.wait_for_log("Legacy TypeLoad enabled:", "HandleEventSet: type=TypeLoad")
        self.assertEqual(1, log.count("Legacy TypeLoad enabled:"))

    @unittest.skipUnless(EDITOR_MDB.is_file(), "Set UNITY_DEBUG_TEST_EDITOR_MDB to the real Editor .mdb")
    def test_editor_mdb_read_only_benchmark(self):
        env = {**self.env, "UNITY_DEBUG_BENCH_ADAPTER": str(ADAPTER.with_name("Mono.Debugging.Soft.dll")),
               "UNITY_DEBUG_BENCH_MDB": str(EDITOR_MDB)}
        script = r"""
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

public class MdbBenchmark
{
    public static void Measure(string mdb, string source, string expectedType)
    {
        var index = Assembly.LoadFrom(Environment.GetEnvironmentVariable("UNITY_DEBUG_BENCH_ADAPTER"))
            .GetType("Mono.Debugging.Soft.MdbSourceIndex", true);
        var open = index.GetMethod("TryOpen");
        var lookup = index.GetMethod("GetTypeNames");
        Guid mvid;
        using (var reader = new BinaryReader(File.OpenRead(mdb))) {
            reader.BaseStream.Position = 16;
            mvid = new Guid(reader.ReadBytes(16));
        }
        Func<Guid> targetMvid = () => mvid;
        var timer = Stopwatch.StartNew();
        var symbols = open.Invoke(null, new object[] { mdb.Substring(0, mdb.Length - 4) });
        double scan = timer.Elapsed.TotalMilliseconds;
        var names = (string[])lookup.Invoke(symbols, new object[] { source, targetMvid });
        double first = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var cached = lookup.Invoke(symbols, new object[] { source.ToUpperInvariant(), targetMvid });
        double warm = timer.Elapsed.TotalMilliseconds;
        if (!ReferenceEquals(names, cached) || Array.IndexOf(names, expectedType) < 0)
            throw new InvalidDataException("Missing type or case-insensitive cache miss: " + string.Join(", ", names));
        Console.WriteLine("{0} ({1} bytes), source scan {2:F2} ms, first lookup {3:F2} ms, cached {4:F3} ms",
            Path.GetFileName(mdb), new FileInfo(mdb).Length, scan, first, warm);
        Console.WriteLine(string.Join(", ", names));
    }
}
'@
$mdb = $env:UNITY_DEBUG_BENCH_MDB
[MdbBenchmark]::Measure($mdb, 'BRMapAreaEdgeEditorHelper.cs', 'BattleRoyale.BRMapAreaEdgeEditorHelper')
$runtimeMdb = Join-Path (Split-Path $mdb) 'Assembly-CSharp.dll.mdb'
if (Test-Path -LiteralPath $runtimeMdb) {
    [MdbBenchmark]::Measure($runtimeMdb, 'BRMapAreaEdge.cs', 'BattleRoyale.BRMapAreaEdge')
}
        """
        powershell = Path(os.environ["WINDIR"]) / "SysWOW64/WindowsPowerShell/v1.0/powershell.exe"
        result = subprocess.run([str(powershell), "-NoProfile", "-NonInteractive", "-Command", script],
                                env=env, capture_output=True, text=True, timeout=20)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("BattleRoyale.BRMapAreaEdgeEditorHelper", result.stdout)
        print(result.stdout.strip(), flush=True)

    @unittest.skipUnless(MONO, "Set UNITY_DEBUG_TEST_MONO for live Mono")
    def test_live_mono_evaluate_direct_paths_and_parser_fallback(self):
        self.env["UNITY_DEBUG_DIAG"] = "1"
        locator, _, _, source = self.start_mono(MONO, suspend=True)
        dap = LiveDap(self, self.start_process([str(ADAPTER)]))
        dap.success(*INITIALIZE)
        dap.success("setBreakpoints", self.source_breakpoint(source, "// Breakpoint"))
        dap.success("attach", {"name": f"Unity Editor ({locator.pid})"})
        stopped = dap.event("stopped")
        stack = dap.success("stackTrace", {"threadId": stopped["threadId"]})["stackFrames"]
        eval_args = {"frameId": stack[0]["id"], "context": "watch"}
        log_file = self.log_directory / LOG_NAME

        for expression, expected, path in (
            ("count", "0", "direct"),
            ("parameter", "13", "direct"),
            (" this.hp ", "31", "direct"),
            ("hp", "31", "direct"),
            ("holder.Nested.Value", "17", "direct"),
            ("holder.Auto.Value", "17", "direct"),
            ("samples[1]", "41", "direct"),
            ("items[0].Value", "17", "direct"),
            ("@class", "59", "direct"),
            ("holder.Reads", "0", "direct"),
            ("Increment(count)", "1", "expression parser"),
            ("count + 4", "4", "expression parser"),
            ("list[1]", "41", "expression parser"),
            ("samples[parameter]", "0", "expression parser"),
            ("true", "true", "expression parser"),
            ("holder.Locked", "7", "expression parser"),
            ("holder.Reads", "1", "direct"),
        ):
            with self.subTest(expression=expression):
                start = len(log_file.read_text(encoding="utf-8"))
                result = dap.success("evaluate", {**eval_args, "expression": expression})
                self.assertEqual(expected, result["result"])
                self.assertIn(f"[DIAG] Evaluate path: {path}", log_file.read_text(encoding="utf-8")[start:])

        for expression in ("missing", "holder.Missing", "samples[-1]", "samples[70]", "samples[2147483648]"):
            with self.subTest(expression=expression):
                start = len(log_file.read_text(encoding="utf-8"))
                response = dap.request("evaluate", {**eval_args, "expression": expression})
                self.assertNotIn(response.get("body", {}).get("result"), ("0", "41"))
                self.assertIn("[DIAG] Evaluate path: expression parser", log_file.read_text(encoding="utf-8")[start:])

    def pipeline_sample(self, mono, legacy, enabled):
        label = ("SDB 2.1" if legacy else "modern Mono") + (" pipelined" if enabled else " serial")
        self.env["UNITY_DEBUG_DIAG"] = "1"
        self.env["UNITY_DEBUG_DISABLE_PIPELINING"] = "0" if enabled else "1"
        log_name = "pipeline-on" if enabled else "pipeline-off"
        self.log_directory = self.root / log_name
        self.env["UNITY_DEBUG_LOG_DIR"] = str(self.log_directory)
        self.env["MONO_SDB_LOG"] = str(self.root / (log_name + "-{0}.log"))
        locator, target, output, source = self.start_mono(mono, legacy=legacy, suspend=not legacy, pipeline=True)
        if legacy:
            self.assertEqual("ready", receive(output).decode("utf-8-sig").strip())
        adapter = self.start_process([str(ADAPTER)])
        dap = LiveDap(self, adapter)
        dap.success(*INITIALIZE)
        dap.success("attach", {"name": f"Unity Editor ({locator.pid})"})
        log = self.wait_for_log("[DIAG] EventHandler: loop started")
        if legacy:
            self.assertIn("vmVersion=2.1,", log)
        else:
            self.assertEqual("ready", receive(output).decode("utf-8-sig").strip())

        breakpoint = self.source_breakpoint(source, "// Pipeline breakpoint")
        stop_line = breakpoint["breakpoints"][0]["line"]
        dap.success("setBreakpoints", breakpoint)
        self.wait_for_log(f"[DIAG] Breakpoint {source}:{stop_line}: Bound")
        target.stdin.write(b"go\n")
        target.stdin.flush()
        stopped = dap.event("stopped")
        self.assertEqual("breakpoint", stopped["reason"])

        wire_log = next(self.root.glob(log_name + "-*.log"))
        metrics = {}

        def measured(name, command, args):
            begin = len(wire_log.read_bytes())
            start = time.perf_counter()
            result = dap.success(command, args)
            elapsed = (time.perf_counter() - start) * 1000
            lines = wire_log.read_bytes()[begin:].decode("utf-8").splitlines()
            packets = sum(line.startswith("Packet:") for line in lines)
            waves = [int(line.split("requests=")[1].split(",")[0])
                     for line in lines if line.startswith("Pipeline:")]
            metrics[name] = packets - sum(waves), len(waves)
            print(f"{label}, {name}: {elapsed:.2f} ms, {packets} packets, "
                  f"{metrics[name][0]} individual exchanges, {sum(waves)} pipelined in {len(waves)} batches",
                  flush=True)
            return result

        stack = measured("stackTrace", "stackTrace", {"threadId": stopped["threadId"], "levels": 25})["stackFrames"]
        self.assertEqual(("MonoTarget.PipelineStop", stop_line, source),
                         (stack[0]["name"], stack[0]["line"], Path(stack[0]["source"]["path"])))
        frames_source = self.root / "PipelineFrames.CS"
        frames_text = frames_source.read_text().splitlines()
        for frame, n in zip(stack[1:21], range(20, 0, -1), strict=True):
            method = f"Frame{n:02d}"
            line = next(i for i, text in enumerate(frames_text, 1) if f"void {method}(" in text)
            self.assertEqual((f"PipelineFrames.{method}", line, frames_source),
                             (frame["name"], frame["line"], Path(frame["source"]["path"])))

        eval_args = {"frameId": stack[0]["id"], "context": "watch"}
        data = dap.success("evaluate", {**eval_args, "expression": "data"})["variablesReference"]

        def as_map(response):
            return {v["name"]: v for v in response["variables"]}

        def children(reference):
            return as_map(dap.success("variables", {"variablesReference": reference}))

        fields = as_map(measured("mixed fields", "variables", {"variablesReference": data}))
        for n in range(6):
            self.assertEqual(str(10 + n), fields[f"Int{n}"]["value"])
        for n in range(8):
            self.assertEqual(f"text-{n}", json.loads(fields[f"Text{n}"]["value"]))
        self.assertEqual("x" * 100 + "…", json.loads(fields["LongText"]["value"]))
        self.assertEqual("x" * 140, json.loads(dap.success("evaluate", {**eval_args, "expression": "data.LongText"})["result"]))
        for n in range(4):
            self.assertEqual(str(30 + n), children(fields[f"Leaf{n}"]["variablesReference"])["Number"]["value"])
        self.assertEqual("71", children(fields["Struct"]["variablesReference"])["Number"]["value"])
        self.assertEqual("20", children(fields["Numbers"]["variablesReference"])["[0]"]["value"])
        self.assertEqual("23", children(fields["MoreNumbers"]["variablesReference"])["[1]"]["value"])
        statics = fields["Static members"]["variablesReference"]
        static_vars = children(statics)
        self.assertEqual("42", static_vars["StaticNumber"]["value"])
        self.assertEqual("static", json.loads(static_vars["StaticText"]["value"]))
        self.assertEqual("44", children(static_vars["StaticLeaf"]["variablesReference"])["Number"]["value"])

        texts = as_map(measured("string[40]", "variables", {"variablesReference": fields["Texts"]["variablesReference"]}))
        objects = as_map(measured("object[40]", "variables", {"variablesReference": fields["Objects"]["variablesReference"]}))
        self.assertEqual(40, len(texts))
        self.assertEqual(40, len(objects))
        for n in range(40):
            self.assertEqual(f"item-{n}" if n != 39 else "z" * 100 + "…", json.loads(texts[f"[{n}]"]["value"]))
            item = objects[f"[{n}]"]
            if n % 5 == 0:
                self.assertEqual(f"object-{n}", json.loads(item["value"]))
            elif n % 5 == 1:
                self.assertEqual(str(n), children(item["variablesReference"])["Number"]["value"])
            elif n % 5 == 2:
                self.assertEqual(str(n), item["value"])
            elif n % 5 == 3:
                self.assertEqual(str(n), children(item["variablesReference"])["[0]"]["value"])
            else:
                self.assertEqual("(null)", item["value"])

        for reference, name in ((data, "Int0"), (statics, "StaticNumber"), (fields["Texts"]["variablesReference"], "[2]")):
            submitted = '"changed"' if name == "[2]" else "77"
            changed = dap.success("setVariable", {"variablesReference": reference, "name": name, "value": submitted})
            self.assertEqual(submitted, changed["value"])
        self.assert_error(dap.request("setVariable", {"variablesReference": data, "name": "Locked", "value": "0"}),
                          3016, "read-only")

        dap.success("disconnect", {})
        adapter.stdin.close()
        self.assertEqual(0, adapter.wait(timeout=5))
        self.assertEqual(b"77|77|changed", receive(output).strip())
        for process in (target, locator):
            process.stdin.close()
            self.assertEqual(0, process.wait(timeout=5))
        return metrics

    def check_pipelining(self, mono, legacy):
        baseline = self.pipeline_sample(mono, legacy, enabled=False)
        candidate = self.pipeline_sample(mono, legacy, enabled=True)
        for name, (individual, batches) in candidate.items():
            self.assertGreater(batches, 0, name)
            self.assertLess(individual + batches, baseline[name][0], name)

    def test_sdb_pipeline_reply_errors_and_disconnect(self):
        # The peer waits for three requests before replying to any of them,
        # then either reorders the replies or closes with two outstanding.
        script = r"""
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom($env:UNITY_DEBUG_TEST_SDB_ASSEMBLY)
$endpoint = [Net.IPEndPoint]::new([Net.IPAddress]::Loopback, [int]$env:UNITY_DEBUG_TEST_SDB_PORT)
$manager = $assembly.GetType('Mono.Debugger.Soft.VirtualMachineManager', $true)
$vm = $manager.GetMethod('Connect', [type[]]@([Net.IPEndPoint])).Invoke($null, @($endpoint))
$flags = [Reflection.BindingFlags]'Instance,NonPublic'
$connection = $vm.GetType().GetField('conn', $flags).GetValue($vm)
$connectionType = $assembly.GetType('Mono.Debugger.Soft.Connection', $true)
$batchType = $connectionType.GetNestedType('RequestBatch', [Reflection.BindingFlags]::NonPublic)
$batch = $batchType.GetConstructors($flags)[0].Invoke(@($connection, 'test'))
$readName = $connectionType.GetMethod('Method_GetName', $flags, $null,
    [type[]]@($batchType, [long], [Action[string]]), $null)
$names = [Collections.Generic.List[string]]::new()
$capture = [Action[string]] { param([string]$value) $names.Add($value) }
foreach ($id in 11..13) {
    $null = $readName.Invoke($connection, @($batch, [long]$id, $capture))
}
try {
    $null = $batchType.GetMethod('Flush', $flags, $null, [type[]]@(), $null).Invoke($batch, @())
    if ($env:UNITY_DEBUG_TEST_SDB_DISCONNECT -eq '1' -or ($names -join ',') -ne 'first,last') {
        throw "Unexpected successful replies: $names"
    }
    $vm.Disconnect()
} catch {
    $failure = $_.Exception
    while ($failure.InnerException) { $failure = $failure.InnerException }
    if ($env:UNITY_DEBUG_TEST_SDB_DISCONNECT -ne '1' -or $names.Count -ne 0 -or
        $failure.GetType().Name -ne 'VMDisconnectedException') {
        throw
    }
}
"""

        def run_peer(listener, disconnect):
            with listener.accept()[0] as peer:
                peer.settimeout(6)
                with peer.makefile("rb") as stream:
                    peer.sendall(b"DWP-Handshake")
                    self.assertEqual(b"DWP-Handshake", stream.read(13))

                    def request(expected):
                        header = stream.read(11)
                        self.assertEqual(11, len(header))
                        length, packet_id, flags, group, command = struct.unpack(">IIBBB", header)
                        self.assertEqual((0, *expected), (flags, group, command))
                        return packet_id, stream.read(length - 11)

                    def reply(packet_id, body=b"", code=0):
                        peer.sendall(struct.pack(">IIBH", 11 + len(body), packet_id, 128, code) + body)

                    def wire_string(value):
                        return struct.pack(">I", len(value)) + value

                    reply(request((1, 1))[0], wire_string(b"test SDB") + struct.pack(">II", 2, 1))
                    reply(request((1, 8))[0])
                    reply(request((20, 1))[0], struct.pack(">I", 1))
                    batch = [request((22, 1)) for _ in range(3)]
                    self.assertEqual([11, 12, 13], [struct.unpack(">I", body)[0] for _, body in batch])
                    reply(batch[2][0], wire_string(b"last"))
                    if not disconnect:
                        reply(batch[1][0], code=103)  # ERR_UNLOADED
                        reply(batch[0][0], wire_string(b"first"))
                        self.assertEqual(b"", peer.recv(1))
            return True

        for disconnect in (False, True):
            with self.subTest(disconnect=disconnect), socket.socket() as listener:
                listener.bind(("127.0.0.1", 0))
                listener.listen()
                listener.settimeout(6)
                result = Queue()

                def serve():
                    try:
                        result.put(run_peer(listener, disconnect))
                    except Exception as error:
                        result.put(error)

                worker = Thread(target=serve, daemon=True)
                worker.start()
                env = {**self.env,
                       "UNITY_DEBUG_TEST_SDB_ASSEMBLY": str(ADAPTER.with_name("Mono.Debugger.Soft.dll")),
                       "UNITY_DEBUG_TEST_SDB_PORT": str(listener.getsockname()[1]),
                       "UNITY_DEBUG_TEST_SDB_DISCONNECT": str(int(disconnect))}
                start = time.monotonic()
                process = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
                                         env=env, capture_output=True, text=True, timeout=8)
                self.assertTrue(receive(result))
                self.assertEqual(0, process.returncode, process.stdout + process.stderr)
                self.assertLess(time.monotonic() - start, 7)
                worker.join(timeout=1)
        print("Synthetic SDB peer: out-of-order replies, ERR_UNLOADED and disconnect validated", flush=True)

    @unittest.skipUnless(LEGACY_MONO, "Set UNITY_DEBUG_TEST_LEGACY_MONO for SDB 2.1")
    def test_live_mono_21_pipelined_stack_and_children(self):
        self.check_pipelining(LEGACY_MONO, legacy=True)

    @unittest.skipUnless(MONO, "Set UNITY_DEBUG_TEST_MONO for live Mono")
    def test_live_mono_pipelined_stack_and_children(self):
        self.check_pipelining(MONO, legacy=False)

    @unittest.skipUnless(MONO, "Set UNITY_DEBUG_TEST_MONO for live Mono")
    def test_live_mono_breakpoint_step_pause_and_eof(self):
        locator, target, ticks, source = self.start_mono(MONO, suspend=True)
        adapter = self.start_process([str(ADAPTER)], stderr=subprocess.PIPE)
        dap = LiveDap(self, adapter)
        request, success, event = dap.request, dap.success, dap.event

        def stack_and_locals(thread_id):
            stack = success("stackTrace", {"threadId": thread_id})["stackFrames"]
            frame_id = stack[0]["id"]
            scopes = success("scopes", {"frameId": frame_id})["scopes"]
            return frame_id, next(scope["variablesReference"] for scope in scopes
                                  if scope["name"] == "Local")

        success(*INITIALIZE)
        source_args = self.source_breakpoint(source, "// Breakpoint")
        success("setBreakpoints", source_args)
        success("attach", {"name": f"Unity Editor ({locator.pid})"})
        stopped = event("stopped")
        self.assertEqual("breakpoint", stopped["reason"])
        thread_id = stopped["threadId"]
        thread_args = {"threadId": thread_id}
        frame, variables = stack_and_locals(thread_id)
        variable_args = {"variablesReference": variables, "name": "count"}
        updated = success("setVariable", {**variable_args, "value": "00042"})
        self.assertEqual({"value": "42", "type": "int", "variablesReference": 0}, updated)
        for text in ("  spaced  ", ""):
            updated = success("setVariable", {"variablesReference": variables,
                                              "name": "text", "value": json.dumps(text)})
            self.assertEqual(text, json.loads(updated["value"]))
        locals_ = success("variables", {"variablesReference": variables})["variables"]
        holder = next(value for value in locals_ if value["name"] == "holder")
        eval_args = {"frameId": frame, "context": "watch"}
        evaluated = success("evaluate", {**eval_args, "expression": "holder"})
        self.assertEqual("0", success("evaluate", {**eval_args, "expression": "holder.Reads"})["result"])
        holder_ref = holder["variablesReference"]
        evaluated_ref = evaluated["variablesReference"]
        self.assertGreater(holder_ref, 0)
        self.assertGreater(evaluated_ref, 0)
        update = success("setVariable", {"variablesReference": holder_ref, "name": "Mutable", "value": "23"})
        self.assertEqual("23", update["value"])
        children = success("variables", {"variablesReference": evaluated_ref})["variables"]
        self.assertEqual("23", next(value["value"] for value in children if value["name"] == "Mutable"))
        self.assertGreater(int(success("evaluate", {**eval_args, "expression": "holder.Reads"})["result"]), 0)
        nested = next(value for value in children if value["name"] == "Nested")
        grandchildren = success("variables", {"variablesReference": nested["variablesReference"]})["variables"]
        self.assertEqual("17", next(value["value"] for value in grandchildren if value["name"] == "Value"))
        samples = next(value for value in locals_ if value["name"] == "samples")
        self.assertEqual(70, len(success("variables", {"variablesReference": samples["variablesReference"]})["variables"]))
        self.assert_error(request("setVariable", {"variablesReference": holder["variablesReference"],
                                                  "name": "Locked", "value": "0"}),
                          3016, "read-only")
        self.assert_error(request("setVariable", {**variable_args, "name": "missing", "value": "0"}),
                          3016, "not found")

        for command in ("stepIn", "stepOut", "next"):
            success(command, thread_args)
            self.assertEqual({"allThreadsContinued": True, "reason": command}, event("continued"))
            self.assertEqual("step", event("stopped")["reason"])

        frame, variables = stack_and_locals(thread_id)
        success("setBreakpoints", {**source_args, "breakpoints": []})
        success("continue", thread_args)
        self.assertEqual({"allThreadsContinued": True, "reason": "continue"}, event("continued"))
        self.assert_error(request("scopes", {"frameId": frame}), 1020, "Invalid stack frame")
        self.assert_error(request("setVariable", {"variablesReference": variables,
                                                 "name": "count", "value": "0"}), 3016, "not found")
        for command in ("continue", "next", "stepIn", "stepOut"):
            self.assert_error(request(command, thread_args), 3015, "target is not stopped")

        success("pause", thread_args)
        self.assertEqual("pause", event("stopped")["reason"])
        while not ticks.empty():
            receive(ticks)
        adapter.stdin.close()
        self.assertEqual(0, adapter.wait(timeout=15))
        dap.reader.join(timeout=5)
        self.assertFalse(dap.reader.is_alive())
        self.assertGreaterEqual(int(receive(ticks).decode("utf-8-sig")), 43)
        self.assertIsNone(target.poll(), "The target must still be alive after detach")
        log = (self.log_directory / LOG_NAME).read_text(encoding="utf-8")
        self.assertIn("Disconnected debugger: DAP input closed", log)
        self.assertNotIn("[DIAG]", log)
        self.assertNotIn("Continue during disconnect failed", log)
        self.assertNotIn("Detach failed", log)
        self.assertIn("Session Terminated", log)


if __name__ == "__main__":
    unittest.main()
