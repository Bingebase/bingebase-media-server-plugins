// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Globalization;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// Every time this plugin sends is UTC ISO 8601 with milliseconds and a Z
    /// ("2026-12-11T20:15:03.000Z"). The server never guesses a zone and does not read a time
    /// without the Z (the Kodi lesson: add-ons that sent local wall time produced watches off by
    /// the box's UTC offset).
    /// </summary>
    public static class UtcTime
    {
        /// <summary>
        /// A stored date before this is a placeholder (DateTime.MinValue and the like), not a real
        /// play: an import item with it is sent without lastPlayedUtc ("date unknown").
        /// </summary>
        public static readonly DateTime MinSane = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private const string Format = Wire.TimeFormat;

        /// <summary>
        /// Formats a time as UTC with a Z, to the millisecond. A <see cref="DateTimeKind.Local"/>
        /// time is converted with ToUniversalTime. A <see cref="DateTimeKind.Unspecified"/> time is
        /// UTC by Jellyfin's convention (it stores user data dates in UTC and the database loses the
        /// kind on the way back): its kind is set to UTC, it is never shifted by the server's zone.
        /// </summary>
        public static string ToWire(DateTime value)
        {
            return AsUtc(value).ToString(Format, CultureInfo.InvariantCulture);
        }

        public static string ToWire(DateTimeOffset value)
        {
            return value.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture);
        }

        /// <summary>The wire form, or null for a missing, default or implausibly early time.</summary>
        public static string? ToWireOrNull(DateTime? value)
        {
            if (value == null)
            {
                return null;
            }

            var utc = AsUtc(value.Value);
            return utc < MinSane ? null : ToWire(utc);
        }

        public static DateTime AsUtc(DateTime value)
        {
            switch (value.Kind)
            {
                case DateTimeKind.Utc: return value;
                case DateTimeKind.Local: return value.ToUniversalTime();
                default: return DateTime.SpecifyKind(value, DateTimeKind.Utc);
            }
        }

        /// <summary>Reads a time this plugin wrote (UTC with Z). Null for anything else.</summary>
        public static DateTime? ParseWire(string? text)
        {
            if (string.IsNullOrEmpty(text) || !text!.EndsWith("Z", StringComparison.Ordinal))
            {
                return null;
            }

            return DateTime.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsed)
                ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc)
                : (DateTime?)null;
        }
    }

    /// <summary>The time source; tests replace it.</summary>
    public interface IClock
    {
        DateTime UtcNow { get; }
    }

    public sealed class SystemClock : IClock
    {
        public static readonly SystemClock Instance = new SystemClock();

        public DateTime UtcNow => DateTime.UtcNow;
    }
}
