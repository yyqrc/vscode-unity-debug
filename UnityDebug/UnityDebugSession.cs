/*---------------------------------------------------------------------------------------------
 *  Copyright (c) Microsoft Corporation. All rights reserved.
 *  Copyright (c) Unity Technologies.
 *  Licensed under the MIT License. See License.txt in the project root for license information.
 *--------------------------------------------------------------------------------------------*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using Mono.Debugging.Client;
using Mono.Debugging.Soft;
using MonoDevelop.Debugger.Soft.Unity;
using Newtonsoft.Json.Linq;
using VSCodeDebug;
using Breakpoint = Mono.Debugging.Client.Breakpoint;
using ExceptionBreakpointsFilter = VSCodeDebug.ExceptionBreakpointsFilter;
using InitializedEvent = VSCodeDebug.InitializedEvent;
using OutputEvent = VSCodeDebug.OutputEvent;
using Scope = VSCodeDebug.Scope;
using Source = VSCodeDebug.Source;
using SourceBreakpoint = VSCodeDebug.SourceBreakpoint;
using StackFrame = Mono.Debugging.Client.StackFrame;
using StoppedEvent = VSCodeDebug.StoppedEvent;
using TerminatedEvent = VSCodeDebug.TerminatedEvent;
using Thread = VSCodeDebug.Thread;
using ThreadEvent = VSCodeDebug.ThreadEvent;
using UnityProcessInfo = MonoDevelop.Debugger.Soft.Unity.UnityProcessInfo;
using Variable = VSCodeDebug.Variable;

namespace UnityDebug
{
    internal class UnityDebugSession : DebugSession
    {
        readonly string[] MONO_EXTENSIONS =
        {
            ".cs", ".csx",
            ".cake",
            ".fs", ".fsi", ".ml", ".mli", ".fsx", ".fsscript",
            ".hx"
        };
        const int MAX_CHILDREN = 100;
        const int MAX_CONNECTION_ATTEMPTS = 10;
        const int CONNECTION_ATTEMPT_INTERVAL = 500;

        AutoResetEvent m_ResumeEvent;
        bool m_DebuggeeExecuting;
        volatile bool m_PauseRequested;
        readonly object m_Lock = new object();
        SoftDebuggerSession m_Session;
        ProcessInfo m_ActiveProcess;
        Dictionary<string, Dictionary<int, Breakpoint>> m_Breakpoints;
        List<Catchpoint> m_Catchpoints;
        readonly List<FunctionBreakpoint> m_FunctionBreakpoints = new List<FunctionBreakpoint>();
        DebuggerSessionOptions m_DebuggerSessionOptions;

        readonly Handles<VariableHandle> m_VariableHandles;
        Handles<StackFrame> m_FrameHandles;
        ObjectValue m_Exception;
        Dictionary<int, Thread> m_SeenThreads;
        bool m_Terminated;
        IUnityDbgConnector unityDebugConnector;

        sealed class VariableHandle
        {
            readonly ObjectValue parent;
            ObjectValue[] children;

            public VariableHandle(ObjectValue[] children)
            {
                this.children = children;
            }

            public VariableHandle(ObjectValue parent)
            {
                this.parent = parent;
            }

            public ObjectValue[] GetChildren()
            {
                return children ?? (children = parent?.GetAllChildren() ?? new ObjectValue[0]);
            }
        }

        public UnityDebugSession()
        {
            Log.Write("Constructing UnityDebugSession");
            m_ResumeEvent = new AutoResetEvent(false);
            m_Breakpoints = new Dictionary<string, Dictionary<int, Breakpoint>>();
            m_VariableHandles = new Handles<VariableHandle>();
            m_FrameHandles = new Handles<StackFrame>();
            m_SeenThreads = new Dictionary<int, Thread>();

            m_DebuggerSessionOptions = new DebuggerSessionOptions
            {
                EvaluationOptions = EvaluationOptions.DefaultOptions
            };

            m_Session = new UnityDebuggerSession();
            m_Session.Breakpoints = new BreakpointStore();

            m_Catchpoints = new List<Catchpoint>();

            m_Session.ExceptionHandler = ex =>
            {
                return true;
            };

            m_Session.LogWriter = (isStdErr, text) =>
            {
                SendOutput(isStdErr ? "stderr" : "stdout", text);
            };

            m_Session.TargetStopped += (sender, e) =>
            {
                if (Log.DiagnosticsEnabled)
                    Log.DiagWrite($"[DIAG] EVENT TargetStopped: thread={e.Thread?.Id}, backtrace={e.Backtrace != null}");
                if (e.Backtrace != null)
                {
                    Frame = e.Backtrace.GetFrame(0);
                }
                else
                {
                    SendOutput("stdout", "e.Bracktrace is null");
                }

                Stopped();
                var reason = m_PauseRequested ? "pause" : "step";
                m_PauseRequested = false;
                SendEvent(CreateStoppedEvent(reason, e.Thread));
                Log.DiagWrite("[DIAG] EVENT TargetStopped: setting m_ResumeEvent");
                m_ResumeEvent.Set();
            };

            m_Session.TargetHitBreakpoint += (sender, e) =>
            {
                m_PauseRequested = false;
                if (Log.DiagnosticsEnabled)
                    Log.DiagWrite($"[DIAG] EVENT TargetHitBreakpoint: thread={e.Thread?.Id}, backtrace frames={e.Backtrace?.FrameCount}");
                Frame = e.Backtrace.GetFrame(0);
                Stopped();
                SendEvent(CreateStoppedEvent("breakpoint", e.Thread));
                Log.DiagWrite("[DIAG] EVENT TargetHitBreakpoint: setting m_ResumeEvent");
                m_ResumeEvent.Set();
            };

            m_Session.TargetExceptionThrown += (sender, e) =>
            {
                m_PauseRequested = false;
                if (Log.DiagnosticsEnabled)
                    Log.DiagWrite($"[DIAG] EVENT TargetExceptionThrown: thread={e.Thread?.Id}");
                Frame = e.Backtrace.GetFrame(0);
                for (var i = 0; i < e.Backtrace.FrameCount; i++)
                {
                    if (!e.Backtrace.GetFrame(i).IsExternalCode)
                    {
                        Frame = e.Backtrace.GetFrame(i);
                        break;
                    }
                }

                Stopped();
                var ex = DebuggerActiveException(allowTargetInvoke: m_Session?.VirtualMachine.Version.AtLeast(2, 9) != false);
                if (ex != null)
                {
                    m_Exception = ex.Instance;
                    SendEvent(CreateStoppedEvent("exception", e.Thread, ex.Message));
                }

                Log.DiagWrite("[DIAG] EVENT TargetExceptionThrown: setting m_ResumeEvent");
                m_ResumeEvent.Set();
            };

            m_Session.TargetUnhandledException += (sender, e) =>
            {
                m_PauseRequested = false;
                Stopped();
                var ex = DebuggerActiveException();
                if (ex != null)
                {
                    m_Exception = ex.Instance;
                    SendEvent(CreateStoppedEvent("exception", e.Thread, ex.Message));
                }

                m_ResumeEvent.Set();
            };

            m_Session.TargetStarted += (sender, e) =>
            {
                Log.DiagWrite("[DIAG] EVENT TargetStarted");
            };

            m_Session.TargetReady += (sender, e) =>
            {
                Log.Write("EVENT TargetReady");
                m_ActiveProcess = m_Session.GetProcesses().SingleOrDefault();
                if (Log.DiagnosticsEnabled)
                    Log.DiagWrite($"[DIAG] EVENT TargetReady: activeProcess={m_ActiveProcess?.Name}");
            };

            m_Session.TargetExited += (sender, e) =>
            {
                Log.Write("EVENT TargetExited");
                DebuggerKill();

                Terminate("target exited");

                m_ResumeEvent.Set();
            };

            m_Session.TargetInterrupted += (sender, e) =>
            {
                m_PauseRequested = false;
                if (e.Backtrace != null)
                {
                    Frame = e.Backtrace.GetFrame(0);
                    Stopped();
                    SendEvent(CreateStoppedEvent("pause", e.Thread));
                }

                Log.DiagWrite("[DIAG] EVENT TargetInterrupted: setting m_ResumeEvent");
                m_ResumeEvent.Set();
            };

            m_Session.TargetEvent += (sender, e) =>
            {
                if (Log.DiagnosticsEnabled)
                    Log.DiagWrite($"[DIAG] EVENT TargetEvent: type={e.GetType().Name}");
            };

            m_Session.TargetThreadStarted += (sender, e) =>
            {
                var tid = (int)e.Thread.Id;
                if (Log.DiagnosticsEnabled)
                    Log.DiagWrite($"[DIAG] EVENT TargetThreadStarted: tid={tid}, name={e.Thread.Name}");
                lock (m_SeenThreads)
                {
                    m_SeenThreads[tid] = new Thread(tid, e.Thread.Name);
                }

                SendEvent(new ThreadEvent("started", tid));
            };

            m_Session.TargetThreadStopped += (sender, e) =>
            {
                var tid = (int)e.Thread.Id;
                if (Log.DiagnosticsEnabled)
                    Log.DiagWrite($"[DIAG] EVENT TargetThreadStopped: tid={tid}");
                lock (m_SeenThreads)
                {
                    m_SeenThreads.Remove(tid);
                }

                SendEvent(new ThreadEvent("exited", tid));
            };

            m_Session.OutputWriter = (isStdErr, text) =>
            {
                SendOutput(isStdErr ? "stderr" : "stdout", text);
            };

            Log.Write("Done constructing UnityDebugSession");
        }

        public StackFrame Frame { get; set; }

        public override void Initialize(Response response, dynamic args)
        {
            var os = Environment.OSVersion;
            if (os.Platform != PlatformID.MacOSX && os.Platform != PlatformID.Unix && os.Platform != PlatformID.Win32NT)
            {
                SendErrorResponse(response, 3000, "Mono Debug is not supported on this platform ({_platform}).", new { _platform = os.Platform.ToString() }, true, true);
                return;
            }

            SendOutput("stdout", "UnityDebug: Initializing");

            SendResponse(response, new Capabilities()
            {
                // This debug adapter does not need the configurationDoneRequest.
                supportsConfigurationDoneRequest = false,

                supportsFunctionBreakpoints = true,

                // This debug adapter support conditional breakpoints.
                supportsConditionalBreakpoints = true,

                // This debug adapter does support a side effect free evaluate request for data hovers.
                supportsEvaluateForHovers = true,

                supportsExceptionOptions = true,

                supportsHitConditionalBreakpoints = true,

                //supportsLogPoints = true,

                supportsSetVariable = true,

                // This debug adapter does not support exception breakpoint filters
                exceptionBreakpointFilters = new ExceptionBreakpointsFilter[0]
            });

            // Mono Debug is ready to accept breakpoints immediately
            SendEvent(new InitializedEvent());
        }

        public override void Launch(Response response, dynamic args)
        {
            Attach(response, args);
        }

        public override void Attach(Response response, dynamic args)
        {
            Log.Write($"UnityDebug: Attach: {response} ; {args}");
            string name = GetString(args, "name");

            SetExceptionBreakpoints(args.__exceptionOptions);

            Log.Write($"UnityDebug: Searching for Unity process '{name}'");
            SendOutput("stdout", "UnityDebug: Searching for Unity process '" + name + "'");

            var processes = UnityAttach.GetAttachableProcesses(name).ToArray();

            if (processes.Length == 0)
            {
                Log.Write($"Could not find target name '{name}'.");
                SendErrorResponse(response, 8001, "Could not find target name '{_name}'. Is it running?", new { _name = name });
                return;
            }

            UnityProcessInfo process;
            if (processes.Length == 1)
            {
                process = processes[0];
            }
            else
            {
                if (!name.Contains("Editor"))
                {
                    TooManyInstances(response, name, processes);
                    return;
                }

                string pathToEditorInstanceJson = GetString(args, "path");
                pathToEditorInstanceJson = CleanPath(pathToEditorInstanceJson);
                if (!File.Exists(pathToEditorInstanceJson))
                {
                    TooManyInstances(response, name, processes);
                    return;
                }

                var jObject = JObject.Parse(File.ReadAllText(pathToEditorInstanceJson.TrimStart('/')));
                var processId = jObject["process_id"].ToObject<int>();
                process = processes.First(p => p.Id == processId);
            }

            var attachInfo = UnityProcessDiscovery.GetUnityAttachInfo(process.Id, ref unityDebugConnector);

            Connect(attachInfo.Address, attachInfo.Port);

            Log.Write($"UnityDebug: Attached to Unity process '{process.Name}' ({process.Id})");
            SendOutput("stdout", "UnityDebug: Attached to Unity process '" + process.Name + "' (" + process.Id + ")\n");
            SendResponse(response);
        }

        static string CleanPath(string pathToEditorInstanceJson)
        {
            var osVersion = Environment.OSVersion;
            if (osVersion.Platform == PlatformID.MacOSX || osVersion.Platform == PlatformID.Unix)
            {
                return pathToEditorInstanceJson;
            }

            return pathToEditorInstanceJson.TrimStart('/');
        }

        void TooManyInstances(Response response, string name, UnityProcessInfo[] processes)
        {
            Log.Write($"Multiple targets with name '{name}' running. Unable to connect.");
            SendErrorResponse(response, 8002, "Multiple targets with name '{_name}' running. Unable to connect.\n" +
                "Use \"Unity Attach Debugger\" from the command palette (View > Command Palette...) to specify which process to attach to.", new { _name = name });

            Log.Write($"UnityDebug: Multiple targets with name '{name}' running. Unable to connect.)");
            SendOutput("stdout", "UnityDebug: Multiple targets with name '" + name + "' running. Unable to connect.\n" +
                "Use \"Unity Attach Debugger\" from the command palette (View > Command Palette...) to specify which process to attach to.");

            foreach (var p in processes)
            {
                Log.Write($"UnityDebug: Found Unity process '{p.Name}' ({p.Id})");
                SendOutput("stdout", "UnityDebug: Found Unity process '" + p.Name + "' (" + p.Id + ")\n");
            }
        }

        void Connect(IPAddress address, int port)
        {
            if (Log.DiagnosticsEnabled)
                Log.DiagWrite($"[DIAG] Connect: {address}:{port}");
            lock (m_Lock)
            {
                var args0 = new SoftDebuggerConnectArgs(string.Empty, address, port)
                {
                    MaxConnectionAttempts = MAX_CONNECTION_ATTEMPTS,
                    TimeBetweenConnectionAttempts = CONNECTION_ATTEMPT_INTERVAL
                };

                Log.DiagWrite("[DIAG] Connect: calling m_Session.Run()...");
                m_Session.Run(new SoftDebuggerStartInfo(args0), m_DebuggerSessionOptions);
                Log.DiagWrite("[DIAG] Connect: m_Session.Run() returned, setting m_DebuggeeExecuting=true");

                m_DebuggeeExecuting = true;
            }
        }

        //---- private ------------------------------------------
        void SetExceptionBreakpoints(dynamic exceptionOptions)
        {
            if (Log.DiagnosticsEnabled)
                Log.DiagWrite($"[DIAG] UnityDebug: SetExceptionBreakpoints: {exceptionOptions}");
            if (exceptionOptions == null)
            {
                return;
            }

            // clear all existig catchpoints
            foreach (var cp in m_Catchpoints)
            {
                m_Session.Breakpoints.Remove(cp);
            }

            m_Catchpoints.Clear();

            var exceptions = exceptionOptions.ToObject<dynamic[]>();
            for (var i = 0; i < exceptions.Length; i++)
            {
                var exception = exceptions[i];

                string exName = null;
                string exBreakMode = exception.breakMode;

                if (exception.path != null)
                {
                    var paths = exception.path.ToObject<dynamic[]>();
                    var path = paths[0];
                    if (path.names != null)
                    {
                        var names = path.names.ToObject<dynamic[]>();
                        if (names.Length > 0)
                        {
                            exName = names[0];
                        }
                    }
                }

                if (exName != null && exBreakMode == "always")
                {
                    m_Catchpoints.Add(m_Session.Breakpoints.AddCatchpoint(exName));
                }
            }
        }

        public override void Disconnect(Response response, dynamic args)
        {
            DisconnectCore("DAP disconnect");
            SendOutput("stdout", "UnityDebug: Disconnected");
            SendResponse(response);
        }

        public void EmergencyDisconnect(string reason)
        {
            try
            {
                DisconnectCore(reason);
            }
            catch (Exception ex)
            {
                Log.LogError("Emergency disconnect failed", ex);
            }
        }

        void DisconnectCore(string reason)
        {
            SoftDebuggerSession session;
            IUnityDbgConnector connector;
            lock (m_Lock)
            {
                session = m_Session;
                connector = unityDebugConnector;
                m_Session = null;
                unityDebugConnector = null;
                m_DebuggeeExecuting = true;
                m_PauseRequested = false;
                m_Breakpoints.Clear();
                m_Catchpoints.Clear();
                m_FunctionBreakpoints.Clear();
                Stopped();
                Frame = null;
            }

            if (session != null)
            {
                try { session.Breakpoints.Clear(); }
                catch (Exception ex) { Log.LogError("Breakpoint cleanup failed", ex); }

                // Session Continue and Detach queue work on background threads.
                // Finish the VM commands here before EOF allows the adapter process to exit.
                var vm = session.VirtualMachine;
                try
                {
                    session.ResumeForDisconnect();
                }
                catch (Exception ex) { Log.LogError("Continue during disconnect failed", ex); }

                try { vm?.Detach(); }
                catch (Exception ex) { Log.LogError("Detach failed", ex); }

                try { session.Adaptor.Dispose(); }
                catch (Exception ex) { Log.LogError("Adaptor dispose failed", ex); }
            }

            // The connector can own the transport used by the VM commands.
            try { connector?.OnDisconnect(); }
            catch (Exception ex) { Log.LogError("Connector disconnect failed", ex); }

            if (session != null || connector != null)
                Log.Write($"Disconnected debugger: {reason}");
        }

        public override void SetFunctionBreakpoints(Response response, dynamic arguments)
        {
            var breakpoints = new List<VSCodeDebug.Breakpoint>();
            var requests = ((JObject)arguments)?["breakpoints"] as JArray;
            lock (m_Lock)
            {
                var session = m_Session;
                foreach (var breakpoint in m_FunctionBreakpoints)
                    session?.Breakpoints.Remove(breakpoint);
                m_FunctionBreakpoints.Clear();

                if (requests != null)
                {
                    foreach (var request in requests.OfType<JObject>())
                    {
                        string name = (string)request["name"];
                        if (session == null || string.IsNullOrWhiteSpace(name))
                        {
                            breakpoints.Add(new VSCodeDebug.Breakpoint(false, 0, 0, "Function name or session missing"));
                            continue;
                        }
                        name = name.Trim();
                        var breakpoint = new FunctionBreakpoint(name, "C#")
                        {
                            ConditionExpression = (string)request["condition"]
                        };
                        var open = name.IndexOf('(');
                        if (open >= 0)
                        {
                            if (!name.EndsWith(")", StringComparison.Ordinal) ||
                                !FunctionBreakpoint.TryParseParameters(name, open + 1, name.Length - 1, out var parameterTypes))
                            {
                                breakpoints.Add(new VSCodeDebug.Breakpoint(false, 0, 0, "Invalid function signature"));
                                continue;
                            }
                            breakpoint.ParamTypes = parameterTypes;
                        }
                        var added = session.Breakpoints.Add(breakpoint);
                        if (added)
                            m_FunctionBreakpoints.Add(breakpoint);
                        breakpoints.Add(new VSCodeDebug.Breakpoint(added, 0, 0, null));
                    }
                }
            }
            SendResponse(response, new SetFunctionBreakpointsBody(breakpoints.ToArray()));
        }

        public override void Continue(Response response, dynamic arguments)
        {
            ResumeTarget(response, "continue", session => session.Continue(), new ContinueResponseBody());
        }

        public override void Next(Response response, dynamic arguments)
        {
            ResumeTarget(response, "next", session => session.NextLine());
        }

        public override void StepIn(Response response, dynamic arguments)
        {
            ResumeTarget(response, "stepIn", session => session.StepLine());
        }

        public override void StepOut(Response response, dynamic arguments)
        {
            ResumeTarget(response, "stepOut", session => session.Finish());
        }

        void ResumeTarget(Response response, string reason, Action<SoftDebuggerSession> resume, ResponseBody body = null)
        {
            lock (m_Lock)
            {
                var session = m_Session;
                if (session == null || !session.IsConnected || session.IsRunning || session.HasExited)
                {
                    SendErrorResponse(response, 3015, reason + ": target is not stopped");
                    return;
                }

                m_ResumeEvent.Reset();
                // Mono raises TargetStarted synchronously before queuing the operation.
                // Publish the transition before a fast step can report its next stop.
                EventHandler onStarted = (sender, args) => MarkContinued(reason);
                session.TargetStarted += onStarted;
                try
                {
                    resume(session);
                }
                finally
                {
                    session.TargetStarted -= onStarted;
                }
            }
            SendResponse(response, body);
        }

        public override void Pause(Response response, dynamic arguments)
        {
            if (Log.DiagnosticsEnabled)
                Log.DiagWrite($"[DIAG] UnityDebug: Pause: {response} ; {arguments}");
            SendResponse(response);
            PauseDebugger();
        }

        void PauseDebugger()
        {
            lock (m_Lock)
            {
                if (m_Session != null && m_Session.IsRunning)
                {
                    m_PauseRequested = true;
                    m_Session.Stop();
                }
            }
        }

        protected override void SetVariable(Response response, object arguments)
        {
            var reference = GetInt(arguments, "variablesReference", -1);
            if (reference == -1)
            {
                SendErrorResponse(response, 3009, "setVariable: property 'variablesReference' is missing", null, false, true);
                return;
            }

            var args = arguments as JObject;
            var nameToken = args?["name"];
            var name = nameToken?.Type == JTokenType.String ? (string)nameToken : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                SendErrorResponse(response, 3016, "setVariable: property 'name' must be a non-empty string", null, false, true);
                return;
            }

            var valueToken = args["value"];
            if (valueToken?.Type != JTokenType.String)
            {
                SendErrorResponse(response, 3016, "setVariable: property 'value' must be a string", null, false, true);
                return;
            }

            if (m_VariableHandles.TryGet(reference, out var handle))
            {
                foreach (var v in handle.GetChildren().Take(MAX_CHILDREN))
                {
                    if (v.IsError)
                        continue;
                    v.WaitHandle.WaitOne();
                    if (v.Name != name)
                        continue;

                    if (v.IsReadOnly)
                    {
                        SendErrorResponse(response, 3016, "setVariable: variable is read-only", null, false, true);
                        return;
                    }

                    try
                    {
                        v.Value = (string)valueToken;
                        var updated = CreateVariable(v);
                        SendResponse(response, new SetVariablesResponseBody(updated.value, updated.type, updated.variablesReference));
                    }
                    catch (Exception ex)
                    {
                        SendErrorResponse(response, 3016, "setVariable failed: " + ex.Message, null, false, true);
                    }
                    return;
                }
            }

            SendErrorResponse(response, 3016, "setVariable: variable was not found in the supplied reference", null, false, true);
        }

        public override void SetExceptionBreakpoints(Response response, dynamic arguments)
        {
            if (Log.DiagnosticsEnabled)
                Log.DiagWrite($"[DIAG] UnityDebug: StepIn: {response} ; {arguments}");
            SetExceptionBreakpoints(arguments.exceptionOptions);
            SendResponse(response);
        }

        public override void SetBreakpoints(Response response, dynamic arguments)
        {
            if (Log.DiagnosticsEnabled)
                Log.DiagWrite($"[DIAG] SetBreakpoints: enter");
            string path = null;

            if (arguments.source != null)
            {
                var p = (string)arguments.source.path;
                if (p != null && p.Trim().Length > 0)
                {
                    path = p;
                }
            }

            if (path == null)
            {
                SendErrorResponse(response, 3010, "setBreakpoints: property 'source' is empty or misformed", null, false, true);
                return;
            }

            if (!HasMonoExtension(path))
            {
                // we only support breakpoints in files mono can handle
                SendResponse(response, new SetBreakpointsResponseBody());
                return;
            }

            SourceBreakpoint[] newBreakpoints = getBreakpoints(arguments, "breakpoints");
            bool sourceModified = (bool)arguments.sourceModified;
            var lines = newBreakpoints.Select(bp => bp.line);

            Dictionary<int, Breakpoint> dictionary = null;
            if (m_Breakpoints.ContainsKey(path))
            {
                dictionary = m_Breakpoints[path];
                var keys = new int[dictionary.Keys.Count];
                dictionary.Keys.CopyTo(keys, 0);
                foreach (var line in keys)
                {
                    if (!lines.Contains(line) || sourceModified)
                    {
                        var breakpoint = dictionary[line];
                        m_Session.Breakpoints.Remove(breakpoint);
                        dictionary.Remove(line);
                    }
                }
            }
            else
            {
                dictionary = new Dictionary<int, Breakpoint>();
                m_Breakpoints[path] = dictionary;
            }

            var responseBreakpoints = new List<VSCodeDebug.Breakpoint>();
            foreach (var breakpoint in newBreakpoints)
            {
                if (!dictionary.ContainsKey(breakpoint.line))
                {
                    try
                    {
                        var bp = m_Session.Breakpoints.Add(path, breakpoint.line);
                        bp.ConditionExpression = breakpoint.condition;
                        if (!string.IsNullOrEmpty(breakpoint.logMessage))
                        {
                            bp.HitAction = HitAction.PrintExpression;
                            bp.TraceExpression = breakpoint.logMessage;
                        }
                        dictionary[breakpoint.line] = bp;
                        responseBreakpoints.Add(new VSCodeDebug.Breakpoint(true, breakpoint.line, breakpoint.column, breakpoint.logMessage));
                    }
                    catch (Exception e)
                    {
                        Log.Write(e.StackTrace);
                        SendErrorResponse(response, 3011, "setBreakpoints: " + e.Message, null, false, true);
                        return;
                    }
                }
                else
                {
                    dictionary[breakpoint.line].ConditionExpression = breakpoint.condition;
                    responseBreakpoints.Add(new VSCodeDebug.Breakpoint(true, breakpoint.line, breakpoint.column, breakpoint.logMessage));
                }
            }

            if (Log.DiagnosticsEnabled)
                Log.DiagWrite($"[DIAG] SetBreakpoints: done, {responseBreakpoints.Count} breakpoints set for {path}");
            SendResponse(response, new SetBreakpointsResponseBody(responseBreakpoints));
        }

        public override void StackTrace(Response response, dynamic arguments)
        {
            if (Log.DiagnosticsEnabled)
                Log.DiagWrite($"[DIAG] UnityDebug: StackTrace: {response} ; {arguments}");
            int maxLevels = GetInt(arguments, "levels", 10);
            int startFrame = GetInt(arguments, "startFrame", 0);
            int threadReference = GetInt(arguments, "threadId", 0);

            WaitForSuspend();

            ThreadInfo thread = DebuggerActiveThread();
            if (thread.Id != threadReference)
            {
                // Console.Error.WriteLine("stackTrace: unexpected: active thread should be the one requested");
                thread = FindThread(threadReference);
                if (thread != null)
                {
                    thread.SetActive();
                }
            }

            var stackFrames = new List<VSCodeDebug.StackFrame>();
            var totalFrames = 0;

            var bt = thread.Backtrace;
            if (bt != null && bt.FrameCount >= 0)
            {
                totalFrames = bt.FrameCount;

                for (var i = startFrame; i < Math.Min(totalFrames, startFrame + maxLevels); i++)
                {
                    var frame = bt.GetFrame(i);

                    string path = frame.SourceLocation.FileName;

                    var hint = "subtle";
                    Source source = null;
                    if (!string.IsNullOrEmpty(path))
                    {
                        string sourceName = Path.GetFileName(path);
                        if (!string.IsNullOrEmpty(sourceName))
                        {
                            if (File.Exists(path))
                            {
                                source = new Source(sourceName, ConvertDebuggerPathToClient(path), 0, "normal");
                                hint = "normal";
                            }
                            else
                            {
                                source = new Source(sourceName, null, 1000, "deemphasize");
                            }
                        }
                    }

                    var frameHandle = m_FrameHandles.Create(frame);
                    string name = frame.SourceLocation.MethodName;
                    int line = frame.SourceLocation.Line;
                    stackFrames.Add(new VSCodeDebug.StackFrame(frameHandle, name, source, ConvertDebuggerLineToClient(line), 0, hint));
                }
            }

            SendResponse(response, new StackTraceResponseBody(stackFrames, totalFrames));
        }

        ThreadInfo DebuggerActiveThread()
        {
            lock (m_Lock)
            {
                return m_Session?.ActiveThread;
            }
        }

        public override void Source(Response response, dynamic arguments)
        {
            SendErrorResponse(response, 1020, "No source available");
        }

        public override void Scopes(Response response, dynamic args)
        {
            int frameId = GetInt(args, "frameId", 0);
            var frame = m_FrameHandles.Get(frameId, null);
            if (frame == null)
            {
                SendErrorResponse(response, 1020, "Invalid stack frame");
                return;
            }

            var scopes = new List<Scope>();

            if (frame.Index == 0 && m_Exception != null)
            {
                scopes.Add(new Scope("Exception", m_VariableHandles.Create(new VariableHandle(new[] { m_Exception }))));
            }

            var locals = new[] { frame.GetThisReference() }.Concat(frame.GetParameters()).Concat(frame.GetLocalVariables()).Where(x => x != null).ToArray();
            if (locals.Length > 0)
            {
                scopes.Add(new Scope("Local", m_VariableHandles.Create(new VariableHandle(locals))));
            }

            SendResponse(response, new ScopesResponseBody(scopes));
        }

        public override void Variables(Response response, dynamic args)
        {
            int reference = GetInt(args, "variablesReference", -1);
            if (reference == -1)
            {
                SendErrorResponse(response, 3009, "variables: property 'variablesReference' is missing", null, false, true);
                return;
            }

            WaitForSuspend();
            var variables = new List<Variable>();

            if (m_VariableHandles.TryGet(reference, out var handle))
            {
                var children = handle.GetChildren();
                if (children.Length > 0)
                {
                    var more = false;
                    if (children.Length > MAX_CHILDREN)
                    {
                        children = children.Take(MAX_CHILDREN).ToArray();
                        more = true;
                    }

                    if (children.Length < 20)
                    {
                        // Wait for all values at once.
                        WaitHandle.WaitAll(children.Select(x => x.WaitHandle).ToArray());
                        variables.AddRange(from v in children where !v.IsError select CreateVariable(v));
                    }
                    else
                    {
                        foreach (var v in children)
                        {
                            if (v.IsError)
                                continue;
                            v.WaitHandle.WaitOne();
                            variables.Add(CreateVariable(v));
                        }
                    }

                    if (more)
                    {
                        variables.Add(new Variable("...", null, null));
                    }
                }
            }

            SendResponse(response, new VariablesResponseBody(variables));
        }

        public override void Threads(Response response, dynamic args)
        {
            var threads = new List<Thread>();
            var process = m_ActiveProcess;
            if (process != null)
            {
                Dictionary<int, Thread> d;
                lock (m_SeenThreads)
                {
                    d = new Dictionary<int, Thread>(m_SeenThreads);
                }

                foreach (var t in process.GetThreads())
                {
                    int tid = (int)t.Id;
                    d[tid] = new Thread(tid, t.Name);
                }

                threads = d.Values.ToList();
            }

            SendResponse(response, new ThreadsResponseBody(threads));
        }

        static readonly HashSet<string> CSharpKeywords = new HashSet<string>(StringComparer.Ordinal)
        {
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
            "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
            "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
            "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
            "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
            "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
            "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
            "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
            "void", "volatile", "while", "__arglist", "__makeref", "__reftype", "__refvalue"
        };

        static bool IsIdentifierStart(char c) =>
            c == '_' || c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z';

        static bool IsDigit(char c) => c >= '0' && c <= '9';

        static string ReadIdentifier(string expression, ref int cursor, bool allowThis, out bool isThis)
        {
            isThis = false;
            bool escaped = cursor < expression.Length && expression[cursor] == '@';
            if (escaped)
                cursor++;
            int start = cursor;
            if (cursor == expression.Length || !IsIdentifierStart(expression[cursor++]))
                return null;
            while (cursor < expression.Length && (IsIdentifierStart(expression[cursor]) || IsDigit(expression[cursor])))
                cursor++;
            var name = expression.Substring(start, cursor - start);
            isThis = allowThis && !escaped && name == "this";
            return escaped || isThis || !CSharpKeywords.Contains(name) ? name : null;
        }

        static bool TryFastEvaluate(StackFrame frame, string expression, EvaluationOptions options, out ObjectValue result)
        {
            result = null;
            var path = expression.Trim();
            int cursor = 0;
            var root = ReadIdentifier(path, ref cursor, true, out var isThis);
            if (root == null)
                return false;

            var steps = new List<(string Member, int Index)>();
            while (cursor < path.Length)
            {
                switch (path[cursor++])
                {
                    case '.':
                        var member = ReadIdentifier(path, ref cursor, false, out _);
                        if (member == null)
                            return false;
                        steps.Add((member, 0));
                        break;
                    case '[':
                        int start = cursor;
                        int index = 0;
                        while (cursor < path.Length && IsDigit(path[cursor]))
                        {
                            int digit = path[cursor++] - '0';
                            if (index > (int.MaxValue - digit) / 10)
                                return false;
                            index = index * 10 + digit;
                        }
                        if (cursor == start || cursor == path.Length || path[cursor++] != ']')
                            return false;
                        steps.Add((null, index));
                        break;
                    default:
                        return false;
                }
            }

            try
            {
                var value = frame.GetValueByPath(isThis ? null : root, steps, options);
                if (value == null)
                    return false;
                value.WaitHandle.WaitOne();
                if (value.IsError || value.IsUnknown || value.IsNotSupported || value.IsImplicitNotSupported)
                    return false;
                result = value;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public override void Evaluate(Response response, dynamic args)
        {
            var expression = GetString(args, "expression");
            var frameId = GetInt(args, "frameId", 0);

            if (expression == null)
            {
                SendError(response, "expression missing");
                return;
            }

            var frame = m_FrameHandles.Get(frameId, null);
            if (frame == null)
            {
                SendError(response, "no active stackframe");
                return;
            }

            var evaluationOptions = m_DebuggerSessionOptions.EvaluationOptions.Clone();
            evaluationOptions.EllipsizeStrings = false;
            evaluationOptions.AllowMethodEvaluation = true;
            bool fast = TryFastEvaluate(frame, expression, evaluationOptions, out ObjectValue val);
            if (Log.DiagnosticsEnabled)
                Log.DiagWrite($"[DIAG] Evaluate path: {(fast ? "direct" : "expression parser")}");
            if (!fast)
            {
                if (!frame.ValidateExpression(expression))
                {
                    SendError(response, "invalid expression");
                    return;
                }
                val = frame.GetExpressionValue(expression, evaluationOptions);
                val.WaitHandle.WaitOne();
            }

            var flags = val.Flags;
            if (flags.HasFlag(ObjectValueFlags.Error) || flags.HasFlag(ObjectValueFlags.NotSupported))
            {
                string error = val.DisplayValue;
                if (error.IndexOf("reference not available in the current evaluation context") > 0)
                {
                    error = "not available";
                }

                SendResponse(response, new EvaluateResponseBody(error));
                return;
            }

            if (flags.HasFlag(ObjectValueFlags.Unknown))
            {
                SendResponse(response, new EvaluateResponseBody("invalid expression"));
                return;
            }

            if (flags.HasFlag(ObjectValueFlags.Object) && flags.HasFlag(ObjectValueFlags.Namespace))
            {
                SendResponse(response, new EvaluateResponseBody("not available"));
                return;
            }

            int handle = 0;
            if (val.HasChildren)
            {
                handle = m_VariableHandles.Create(new VariableHandle(val));
            }

            SendResponse(response, new EvaluateResponseBody(val.DisplayValue, handle));
        }

        void SendError(Response response, string error)
        {
            SendErrorResponse(response, 3014, "Evaluate request failed ({_reason}).", new { _reason = error });
        }

        //---- private ------------------------------------------

        void SendOutput(string category, string data)
        {
            if (!string.IsNullOrEmpty(data))
            {
                if (data[data.Length - 1] != '\n')
                {
                    data += '\n';
                }

                SendEvent(new OutputEvent(category, data));
            }
        }

        void Terminate(string reason)
        {
            if (!m_Terminated)
            {
                SendEvent(new TerminatedEvent());
                m_Terminated = true;
            }
        }

        StoppedEvent CreateStoppedEvent(string reason, ThreadInfo ti, string text = null)
        {
            return new StoppedEvent(ti != null ? (int)ti.Id : 0, reason, text);
        }

        ThreadInfo FindThread(int threadReference)
        {
            if (m_ActiveProcess != null)
            {
                foreach (var t in m_ActiveProcess.GetThreads())
                {
                    if (t.Id == threadReference)
                    {
                        return t;
                    }
                }
            }

            return null;
        }

        void Stopped()
        {
            m_Exception = null;
            m_VariableHandles.Reset();
            m_FrameHandles.Reset();
        }

        void MarkContinued(string reason)
        {
            m_DebuggeeExecuting = true;
            m_VariableHandles.Reset();
            m_FrameHandles.Reset();
            SendEvent(new Event("continued", new { allThreadsContinued = true, reason }));
        }

        Variable CreateVariable(ObjectValue v)
        {
            var dv = v.DisplayValue;
            if (dv.Length > 1 && dv[0] == '{' && dv[dv.Length - 1] == '}')
            {
                dv = dv.Substring(1, dv.Length - 2);
            }

            return new Variable(v.Name, dv, v.TypeName, v.HasChildren ? m_VariableHandles.Create(new VariableHandle(v)) : 0);
        }

        Backtrace DebuggerActiveBacktrace()
        {
            var thr = DebuggerActiveThread();
            return thr == null ? null : thr.Backtrace;
        }

        ExceptionInfo DebuggerActiveException(bool allowTargetInvoke = true)
        {
            var bt = DebuggerActiveBacktrace();
            if (allowTargetInvoke)
                return bt?.GetFrame(0).GetException();
            var options = m_DebuggerSessionOptions.EvaluationOptions.Clone();
            options.AllowTargetInvoke = false;
            return bt?.GetFrame(0).GetException(options);
        }

        bool HasMonoExtension(string path)
        {
            return MONO_EXTENSIONS.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
        }

        static int GetInt(dynamic container, string propertyName, int dflt = 0)
        {
            try
            {
                return (int)container[propertyName];
            }
            catch (Exception)
            {
                // ignore and return default value
            }

            return dflt;
        }

        static string GetString(dynamic args, string property, string dflt = null)
        {
            var s = (string)args[property];
            if (s == null)
            {
                return dflt;
            }

            s = s.Trim();
            if (s.Length == 0)
            {
                return dflt;
            }

            return s;
        }

        static SourceBreakpoint[] getBreakpoints(dynamic args, string property)
        {
            JArray jsonBreakpoints = args[property];
            var breakpoints = jsonBreakpoints.ToObject<SourceBreakpoint[]>();
            return breakpoints ?? new SourceBreakpoint[0];
        }

        void DebuggerKill()
        {
            lock (m_Lock)
            {
                if (m_Session != null)
                {
                    m_DebuggeeExecuting = true;

                    if (!m_Session.HasExited)
                        m_Session.Exit();

                    m_Session.Dispose();
                    m_Session = null;
                }
            }
        }

        void WaitForSuspend([CallerMemberName] string caller = "")
        {
            if (!m_DebuggeeExecuting)
            {
                if (Log.DiagnosticsEnabled)
                    Log.DiagWrite($"[DIAG] WaitForSuspend({caller}): debuggee not executing, skip wait");
                return;
            }

            if (Log.DiagnosticsEnabled)
                Log.DiagWrite($"[DIAG] WaitForSuspend({caller}): waiting for suspend signal (m_DebuggeeExecuting=true)...");
            var sw = Stopwatch.StartNew();

            // 用带超时的 WaitOne，每 5 秒打一次心跳日志，总超时 60 秒报警
            while (true)
            {
                if (m_ResumeEvent.WaitOne(5000))
                {
                    sw.Stop();
                    if (Log.DiagnosticsEnabled)
                        Log.DiagWrite($"[DIAG] WaitForSuspend({caller}): got signal after {sw.ElapsedMilliseconds}ms");
                    m_DebuggeeExecuting = false;
                    return;
                }

                // 超时心跳
                Log.Write($"WaitForSuspend({caller}): still waiting... elapsed={sw.ElapsedMilliseconds}ms, m_Session.IsRunning={m_Session?.IsRunning}, m_Session.HasExited={m_Session?.HasExited}");
                SendOutput("stderr", $"WaitForSuspend({caller}): blocked for {sw.ElapsedMilliseconds}ms waiting for debuggee suspend\n");

                if (sw.ElapsedMilliseconds > 60000)
                {
                    Log.Write($"WaitForSuspend({caller}): TIMEOUT after {sw.ElapsedMilliseconds}ms! Forcing m_DebuggeeExecuting=false to unblock.");
                    SendOutput("stderr", $"WaitForSuspend({caller}): TIMEOUT! DAP message loop may be stuck. Forcing continue.\n");
                    m_DebuggeeExecuting = false;
                    return;
                }
            }
        }
    }
}
