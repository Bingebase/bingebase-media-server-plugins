// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Bingebase.MediaServers.Core
{
    /// <summary>The host's logger, as the core sees it. The host adapts its own logger.</summary>
    public interface ICoreLogger
    {
        void Debug(string message);

        void Info(string message);

        void Warn(string message);

        void Error(string message, Exception? exception = null);
    }

    /// <summary>
    /// Secrets never reach a log: link tokens ("bbms_..."), bearer headers and device codes are
    /// masked in every message and exception text that goes through <see cref="RedactingLogger"/>.
    /// </summary>
    public static class Redaction
    {
        private static readonly Regex LinkToken = new Regex(@"bbms_[A-Za-z0-9_\-]+", RegexOptions.Compiled);
        private static readonly Regex Bearer = new Regex(@"(?i)(bearer\s+)[^\s""',;]+", RegexOptions.Compiled);
        private static readonly Regex JsonSecret = new Regex(@"(?i)(""(?:access_token|device_code|token)""\s*:\s*"")[^""]*("")", RegexOptions.Compiled);

        public static string Redact(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text ?? string.Empty;
            }

            var result = LinkToken.Replace(text, "bbms_[redacted]");
            result = Bearer.Replace(result, "$1[redacted]");
            result = JsonSecret.Replace(result, "$1[redacted]$2");
            return result;
        }
    }

    /// <summary>Wraps the host logger and masks secrets in every line.</summary>
    public sealed class RedactingLogger : ICoreLogger
    {
        private readonly ICoreLogger _inner;

        public RedactingLogger(ICoreLogger inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        public void Debug(string message) => _inner.Debug(Redaction.Redact(message));

        public void Info(string message) => _inner.Info(Redaction.Redact(message));

        public void Warn(string message) => _inner.Warn(Redaction.Redact(message));

        public void Error(string message, Exception? exception = null)
        {
            // The exception text can carry a URL or a body: log its redacted text, not the object.
            var detail = exception == null ? string.Empty : " (" + exception.GetType().Name + ": " + exception.Message + ")";
            _inner.Error(Redaction.Redact(message + detail), null);
        }
    }

    /// <summary>A logger that writes nothing (tests, defaults).</summary>
    public sealed class NullCoreLogger : ICoreLogger
    {
        public static readonly NullCoreLogger Instance = new NullCoreLogger();

        public void Debug(string message)
        {
        }

        public void Info(string message)
        {
        }

        public void Warn(string message)
        {
        }

        public void Error(string message, Exception? exception = null)
        {
        }
    }

    /// <summary>
    /// The last errors, kept in memory for the heartbeat ("last_errors", at most 10) and the
    /// plugin page. Each line is "time area: message", redacted.
    /// </summary>
    public sealed class RecentErrors
    {
        public const int Capacity = 10;
        private readonly object _gate = new object();
        private readonly LinkedList<string> _lines = new LinkedList<string>();
        private readonly IClock _clock;

        public RecentErrors(IClock clock)
        {
            _clock = clock;
        }

        public void Add(string area, string message)
        {
            var line = UtcTime.ToWire(_clock.UtcNow) + " " + area + ": " + Redaction.Redact(message);
            if (line.Length > 500)
            {
                line = line.Substring(0, 500);
            }

            lock (_gate)
            {
                _lines.AddLast(line);
                while (_lines.Count > Capacity)
                {
                    _lines.RemoveFirst();
                }
            }
        }

        public IReadOnlyList<string> Snapshot()
        {
            lock (_gate)
            {
                return new List<string>(_lines);
            }
        }
    }
}
