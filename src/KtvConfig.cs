using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace SyncBeat {
    public class SyncBeatConfig {
        public double LeadMs = 460.0;        // Accompaniment lead constant C (ms)
        public double LyricOffsetMs = 150.0; // TV video lead offset V (ms)
        public string LastAddress = "";      // Last selected ADB device serial
        public bool MirrorVideo = false;     // Default false: 4K native lyrics + scrcpy --no-video
        public int SpectrumTheme = 0;        // 0=Ice, 1=Cyber, 2=Sunset, 3=Frost, 4=AlbumSync, 5=CyanGold
        public bool AutoHideUi = true;       // Auto-fade top/bottom chrome after 5s mouse idle
        public Dictionary<string, double> SongOffsets = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        public double GetSongOffset(string songKey) {
            if (string.IsNullOrWhiteSpace(songKey)) return 0.0;
            double v;
            return SongOffsets.TryGetValue(songKey.Trim(), out v) ? v : 0.0;
        }

        public void SetSongOffset(string songKey, double offsetSec) {
            if (string.IsNullOrWhiteSpace(songKey)) return;
            string k = songKey.Trim();
            if (Math.Abs(offsetSec) < 0.01) SongOffsets.Remove(k);
            else SongOffsets[k] = Math.Round(Clamp(offsetSec, -30.0, 30.0), 2);
        }

        public static SyncBeatConfig Load(string path, string legacyPath = null) {
            var cfg = new SyncBeatConfig();
            string usePath = File.Exists(path) ? path : (!string.IsNullOrEmpty(legacyPath) && File.Exists(legacyPath) ? legacyPath : null);
            if (usePath == null) return cfg;
            try {
                string txt = File.ReadAllText(usePath, Encoding.UTF8);
                var ser = new JavaScriptSerializer();
                var dict = ser.Deserialize<Dictionary<string, object>>(txt);
                if (dict != null) {
                    if (dict.ContainsKey("lead_ms")) cfg.LeadMs = Clamp(Convert.ToDouble(dict["lead_ms"], CultureInfo.InvariantCulture), 0, 3000);
                    if (dict.ContainsKey("lyric_offset_ms")) cfg.LyricOffsetMs = Clamp(Convert.ToDouble(dict["lyric_offset_ms"], CultureInfo.InvariantCulture), -5000, 5000);
                    if (dict.ContainsKey("last_address") && dict["last_address"] != null) cfg.LastAddress = dict["last_address"].ToString();
                    if (dict.ContainsKey("mirror_video")) cfg.MirrorVideo = Convert.ToBoolean(dict["mirror_video"]);
                    if (dict.ContainsKey("spectrum_theme")) cfg.SpectrumTheme = Math.Max(0, Math.Min(5, Convert.ToInt32(dict["spectrum_theme"], CultureInfo.InvariantCulture)));
                    if (dict.ContainsKey("auto_hide_ui")) cfg.AutoHideUi = Convert.ToBoolean(dict["auto_hide_ui"]);
                    if (dict.ContainsKey("song_offsets") && dict["song_offsets"] is Dictionary<string, object>) {
                        var map = (Dictionary<string, object>)dict["song_offsets"];
                        foreach (var kv in map) {
                            try {
                                double val = Clamp(Convert.ToDouble(kv.Value, CultureInfo.InvariantCulture), -30.0, 30.0);
                                if (Math.Abs(val) >= 0.01) cfg.SongOffsets[kv.Key] = Math.Round(val, 2);
                            } catch {}
                        }
                    }
                }
            } catch {}
            return cfg;
        }

        public void Save(string path) {
            try {
                var sb = new StringBuilder();
                sb.Append("{\r\n");
                sb.AppendFormat(CultureInfo.InvariantCulture, "  \"lead_ms\": {0:F1},\r\n", LeadMs);
                sb.AppendFormat(CultureInfo.InvariantCulture, "  \"lyric_offset_ms\": {0:F1},\r\n", LyricOffsetMs);
                sb.AppendFormat(CultureInfo.InvariantCulture, "  \"last_address\": \"{0}\",\r\n", EscapeJson(LastAddress ?? ""));
                sb.AppendFormat(CultureInfo.InvariantCulture, "  \"mirror_video\": {0},\r\n", MirrorVideo ? "true" : "false");
                sb.AppendFormat(CultureInfo.InvariantCulture, "  \"spectrum_theme\": {0},\r\n", SpectrumTheme);
                sb.AppendFormat(CultureInfo.InvariantCulture, "  \"auto_hide_ui\": {0},\r\n", AutoHideUi ? "true" : "false");
                sb.Append("  \"song_offsets\": {");
                int idx = 0;
                foreach (var kv in SongOffsets) {
                    if (idx++ > 0) sb.Append(",");
                    sb.AppendFormat(CultureInfo.InvariantCulture, "\r\n    \"{0}\": {1:F2}", EscapeJson(kv.Key), kv.Value);
                }
                if (idx > 0) sb.Append("\r\n  ");
                sb.Append("}\r\n}\r\n");
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            } catch {}
        }

        static double Clamp(double v, double lo, double hi) { return v < lo ? lo : (v > hi ? hi : v); }
        static string EscapeJson(string s) { return s.Replace("\\", "\\\\").Replace("\"", "\\\""); }
    }
}
