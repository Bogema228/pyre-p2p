using System;
using System.IO;
using System.Text;

namespace PyreP2P.Mod
{
    public static class PeerLogger
    {
        private static readonly object Sync = new object();
        private static StreamWriter _writer;
        private static string _peer = "?";

        public static string LogFilePath { get; private set; }

        public static void Initialize(string peer, string logFilePath)
        {
            lock (Sync)
            {
                _peer = string.IsNullOrWhiteSpace(peer) ? "?" : peer.ToUpperInvariant();
                LogFilePath = logFilePath;
                if (_writer != null)
                {
                    try { _writer.Dispose(); } catch { }
                    _writer = null;
                }

                string dir = Path.GetDirectoryName(logFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var stream = new FileStream(
                    logFilePath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.ReadWrite);

                _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = true
                };
            }
        }

        public static void SetPeerLabel(string peer)
        {
            lock (Sync)
            {
                _peer = string.IsNullOrWhiteSpace(peer) ? "?" : peer.ToUpperInvariant();
            }
        }

        public static void Info(string message)
        {
            Write("INFO", message);
        }

        public static void Error(string message)
        {
            Write("ERROR", message);
        }

        private static void Write(string level, string message)
        {
            string line = string.Format(
                "[{0:HH:mm:ss.fff}] [Peer-{1}] [{2}] {3}",
                DateTime.Now,
                _peer,
                level,
                message);

            lock (Sync)
            {
                _writer?.WriteLine(line);
            }
        }
    }
}
