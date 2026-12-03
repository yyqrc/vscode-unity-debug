using System;
using System.IO;
using System.Text;

namespace UnityDebug
{
	public static class Log
	{
		static readonly string logPath;
		static readonly object writeLock = new object();
		static readonly FileStream stream;

		public static bool Debug { get; set; }
		public static readonly bool DiagnosticsEnabled;

		static Log()
		{
			try
			{
				var diagnostics = Environment.GetEnvironmentVariable("UNITY_DEBUG_DIAG");
				DiagnosticsEnabled = diagnostics == "1" || string.Equals(diagnostics, "true", StringComparison.OrdinalIgnoreCase);

				var directory = Environment.GetEnvironmentVariable("UNITY_DEBUG_LOG_DIR");
				if (string.IsNullOrWhiteSpace(directory))
					directory = Path.Combine(Path.GetTempPath(), "unity-legacy-debug");

				directory = Directory.CreateDirectory(directory).FullName;
				var path = Path.Combine(directory, "UnityDebug-log.txt");
				// Bypass FileStream buffering so each line is immediately readable.
				stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1);
				logPath = path;
				Write("Log\n---\n");
			}
			catch (Exception)
			{
				// Debugging remains available when the log cannot be created.
			}
		}

		public static string GetLogPath(string filename)
		{
			return logPath == null ? null : Path.Combine(Path.GetDirectoryName(logPath), filename);
		}

		static string FormatMessage(string message)
		{
			var time = DateTime.Now.ToString ("HH:mm:ss.ffffff");
			return $"{time}: {message}\n";
		}

		public static void DebugWrite(string message)
		{
			if (Debug)
				Write (message);
		}

		public static void DiagWrite(string message)
		{
			if (DiagnosticsEnabled)
				Write(message);
		}

		public static void LogError(string message, Exception ex)
		{
			Write(message + (ex != null ? Environment.NewLine + ex : string.Empty));
		}

		public static void Write(string message)
		{
			if (stream == null)
				return;

			try
			{
				var buffer = Encoding.UTF8.GetBytes(FormatMessage(message));
				lock (writeLock)
				{
					// Another adapter can also be writing to this path.
					stream.Seek(0, SeekOrigin.End);
					stream.Write(buffer, 0, buffer.Length);
				}
			}
			catch (Exception)
			{
				// A failed log write must not interrupt the debug session.
			}
		}
	}
}

