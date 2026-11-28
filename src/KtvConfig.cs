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
        public string LastAddress = "";      // Phone Wi-Fi ADB IP:port
        public bool MirrorVideo = false;     // Default false: 4K native lyrics + scrcpy --no-video
        public int SpectrumTheme = 0;        // 0=Ice, 1=Cyber, 2=Sunset, 3=Frost, 4=AlbumSync, 5=CyanGold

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
                }
            } catch {}
            return cfg;
        }

        public void Save(string path) {
            try {
                string json = string.Format(CultureInfo.InvariantCulture,
                    "{{\r\n  \"lead_ms\": {0:F1},\r\n  \"lyric_offset_ms\": {1:F1},\r\n  \"last_address\": \"{2}\",\r\n  \"mirror_video\": {3},\r\n  \"spectrum_theme\": {4}\r\n}}\r\n",
                    LeadMs, LyricOffsetMs, EscapeJson(LastAddress ?? ""), MirrorVideo ? "true" : "false", SpectrumTheme);
                File.WriteAllText(path, json, new UTF8Encoding(false));
            } catch {}
        }

        static double Clamp(double v, double lo, double hi) { return v < lo ? lo : (v > hi ? hi : v); }
        static string EscapeJson(string s) { return s.Replace("\\", "\\\\").Replace("\"", "\\\""); }
    }
}
