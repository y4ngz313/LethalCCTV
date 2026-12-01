using System;
using System.IO;
using System.Text;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Unity-free bounded CSV log writer for CctvCameraTrace. Appends across rounds within a
    /// lobby session so leaving a moon never wipes the round's trace, enforces both a per-round
    /// row cap and a total per-file row cap, and rotates to a single .prev.csv backup when a
    /// new session starts or when the file cap is reached.
    /// </summary>
    internal sealed class CctvCameraTraceWriter
    {
        internal const int DefaultMaxRowsPerRound = 5000;
        internal const int DefaultMaxRowsPerFile = 20000;

        private readonly string _filePath;
        private readonly string _prevFilePath;
        private readonly string _header;
        private readonly int _maxRowsPerRound;
        private readonly int _maxRowsPerFile;
        private readonly StringBuilder _buffer = new StringBuilder(16384);

        private int _rowsWrittenThisRound;
        private int _rowsWrittenInCurrentFile;
        private int _bufferedRows;
        private bool _sessionFileInitialized;
        private bool _rotateBeforeNextWrite;

        internal CctvCameraTraceWriter(
            string filePath,
            string header,
            int maxRowsPerRound = DefaultMaxRowsPerRound,
            int maxRowsPerFile = DefaultMaxRowsPerFile)
        {
            _filePath = filePath;
            _prevFilePath = BuildPrevPath(filePath);
            _header = header;
            _maxRowsPerRound = Math.Max(1, maxRowsPerRound);
            _maxRowsPerFile = Math.Max(_maxRowsPerRound, maxRowsPerFile);
        }

        internal string FilePath => _filePath;
        internal string PrevFilePath => _prevFilePath;
        internal int RowsWrittenThisRound => _rowsWrittenThisRound;
        internal int RowsWrittenInCurrentFile => _rowsWrittenInCurrentFile;
        internal int BufferedRows => _bufferedRows;
        internal bool RoundCapReached => _rowsWrittenThisRound >= _maxRowsPerRound;

        internal bool TryBufferRow(string row)
        {
            if (RoundCapReached || string.IsNullOrEmpty(row))
                return false;

            _buffer.Append(row).AppendLine();
            _rowsWrittenThisRound++;
            _bufferedRows++;
            return true;
        }

        /// <summary>
        /// Flushes buffered rows to disk. Returns true when a fresh file was opened on this flush.
        /// </summary>
        internal bool Flush(out bool startedNewFile)
        {
            startedNewFile = false;
            if (_bufferedRows <= 0 || _buffer.Length == 0)
                return false;

            try
            {
                bool needsFreshFile = !_sessionFileInitialized
                    || _rotateBeforeNextWrite
                    || _rowsWrittenInCurrentFile >= _maxRowsPerFile;

                string dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                if (needsFreshFile)
                {
                    RotateExistingFileIfNonEmpty();
                    using (var writer = new StreamWriter(_filePath, append: false, Encoding.UTF8))
                    {
                        writer.WriteLine(_header);
                        writer.Write(_buffer.ToString());
                    }
                    _sessionFileInitialized = true;
                    _rotateBeforeNextWrite = false;
                    _rowsWrittenInCurrentFile = _bufferedRows;
                    startedNewFile = true;
                }
                else
                {
                    using (var writer = new StreamWriter(_filePath, append: true, Encoding.UTF8))
                    {
                        writer.Write(_buffer.ToString());
                    }
                    _rowsWrittenInCurrentFile += _bufferedRows;
                }

                return true;
            }
            finally
            {
                _buffer.Clear();
                _bufferedRows = 0;
            }
        }

        /// <summary>
        /// Ends the current moon round without wiping the session's trace file. Flushes any
        /// buffered rows and resets only the per-round row budget for the next round.
        /// </summary>
        internal void EndRound()
        {
            Flush(out _);
            _rowsWrittenThisRound = 0;
        }

        /// <summary>
        /// Ends the current lobby session (disconnect/shutdown). Flushes remaining rows while
        /// leaving the completed session's file intact on disk; rotation happens lazily only if
        /// a subsequent session writes new rows.
        /// </summary>
        internal void EndSession()
        {
            Flush(out _);
            _rowsWrittenThisRound = 0;
            if (_sessionFileInitialized)
                _rotateBeforeNextWrite = true;
        }

        private void RotateExistingFileIfNonEmpty()
        {
            if (!File.Exists(_filePath))
                return;

            var info = new FileInfo(_filePath);
            if (info.Length <= 0)
                return;

            if (File.Exists(_prevFilePath))
                File.Delete(_prevFilePath);
            File.Move(_filePath, _prevFilePath);
        }

        private static string BuildPrevPath(string filePath)
        {
            string dir = Path.GetDirectoryName(filePath) ?? string.Empty;
            string name = Path.GetFileNameWithoutExtension(filePath);
            string ext = Path.GetExtension(filePath);
            return Path.Combine(dir, name + ".prev" + ext);
        }
    }
}
