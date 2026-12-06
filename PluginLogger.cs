using System;
using System.IO;
using System.Text;
using System.Threading;

namespace XivWorldGrouping
{
    internal static class PluginLogger
    {
        private static readonly object SyncRoot = new object();
        private static StreamWriter? _writer;
        private static string _currentDate = string.Empty;
        private static string _logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Advanced Combat Tracker",
            "XivWorldGrouping",
            "logs");

        public static string LogDirectory
        {
            get
            {
                lock (SyncRoot)
                {
                    return _logDirectory;
                }
            }
        }

        public static void Initialize(string? appDataFolder)
        {
            lock (SyncRoot)
            {
                if (!string.IsNullOrWhiteSpace(appDataFolder))
                {
                    _logDirectory = Path.Combine(appDataFolder, "XivWorldGrouping", "logs");
                }
                Directory.CreateDirectory(_logDirectory);
                EnsureWriterLocked(DateTime.Now);
            }
        }

        public static void Info(string message) => Write("INFO", message, null);

        public static void Warn(string message) => Write("WARN", message, null);

        public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

        public static void Shutdown()
        {
            lock (SyncRoot)
            {
                if (_writer != null)
                {
                    try
                    {
                        _writer.Flush();
                        _writer.Dispose();
                    }
                    catch
                    {
                    }
                    finally
                    {
                        _writer = null;
                        _currentDate = string.Empty;
                    }
                }
            }
        }

        private static void Write(string level, string message, Exception? ex)
        {
            DateTime now = DateTime.Now;
            int tid = Thread.CurrentThread.ManagedThreadId;
            string line = ex == null
                ? $"[{now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [T{tid}] {message}"
                : $"[{now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [T{tid}] {message} | {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}";

            lock (SyncRoot)
            {
                try
                {
                    EnsureWriterLocked(now);
                    _writer?.WriteLine(line);
                }
                catch
                {
                }
            }
        }

        private static void EnsureWriterLocked(DateTime now)
        {
            string dateStr = now.ToString("yyyy-MM-dd");
            if (_writer != null && _currentDate == dateStr)
            {
                return;
            }

            if (_writer != null)
            {
                try
                {
                    _writer.Flush();
                    _writer.Dispose();
                }
                catch
                {
                }
                _writer = null;
            }

            Directory.CreateDirectory(_logDirectory);
            string path = Path.Combine(_logDirectory, $"{dateStr}.log");
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true
            };
            _currentDate = dateStr;
        }
    }
}
