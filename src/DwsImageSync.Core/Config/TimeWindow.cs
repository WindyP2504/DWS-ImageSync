using System;
using System.Globalization;

namespace DwsImageSync
{
    /// <summary>Daily time window "HH:mm-HH:mm"; may cross midnight (22:00-06:00). Empty = always open.</summary>
    public sealed class TimeWindow
    {
        private readonly TimeSpan start;
        private readonly TimeSpan end;
        private readonly bool always;

        private TimeWindow(TimeSpan start, TimeSpan end, bool always)
        {
            this.start = start;
            this.end = end;
            this.always = always;
        }

        public static readonly TimeWindow Always = new TimeWindow(TimeSpan.Zero, TimeSpan.Zero, true);

        public static bool TryParse(string text, out TimeWindow window)
        {
            window = Always;
            if (string.IsNullOrWhiteSpace(text)) return true;
            string[] parts = text.Split('-');
            if (parts.Length != 2) return false;
            TimeSpan s, e;
            if (!TimeSpan.TryParseExact(parts[0].Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out s)) return false;
            if (!TimeSpan.TryParseExact(parts[1].Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out e)) return false;
            if (s == e) return true; // same start and end = whole day
            window = new TimeWindow(s, e, false);
            return true;
        }

        public static TimeWindow Parse(string text)
        {
            TimeWindow window;
            if (!TryParse(text, out window)) throw new FormatException("Invalid time window: " + text);
            return window;
        }

        public bool IsOpen(DateTime localTime)
        {
            if (always) return true;
            TimeSpan t = localTime.TimeOfDay;
            return start < end ? (t >= start && t < end) : (t >= start || t < end);
        }

        public override string ToString()
        {
            return always ? "always" : start.ToString(@"hh\:mm") + "-" + end.ToString(@"hh\:mm");
        }
    }
}
