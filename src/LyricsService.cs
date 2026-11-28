using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace SyncBeat {
    public class LyricWord {
        public double StartSec;
        public double EndSec;
        public string Text;
    }

    public class LyricLine {
        public double StartSec;
        public double EndSec;
        public string Text;
        public List<LyricWord> Words; // Non-null for word-by-word YRC lyrics
    }

    public class LyricsDocument {
        public string Query;
        public string Title;
        public string Artist;
        public string Source;
        public double DurationSec;
        public List<LyricLine> Lines = new List<LyricLine>();
    }

    public class LyricsService {
        readonly string cacheDir;
        static readonly HttpClient http = BuildClient();

        static HttpClient BuildClient() {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(7) };
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            return c;
        }

        public LyricsService(string baseDir) {
            cacheDir = Path.Combine(baseDir, "lyrics_cache");
            try { Directory.CreateDirectory(cacheDir); } catch {}
        }

        public static string CleanSongQuery(string rawTitle) {
            if (string.IsNullOrWhiteSpace(rawTitle)) return "";
            string s = rawTitle.Trim();
            s = Regex.Replace(s, @"\s*-\s*QQ音乐.*$", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"^QQ音乐\s*$", "", RegexOptions.IgnoreCase);
            // Replace " - " separator with space for cleaner search matching
            s = Regex.Replace(s, @"\s+-\s+", " ");
            return s.Trim();
        }

        static string SanitizeFile(string s) {
            var sb = new StringBuilder();
            foreach (char c in s) {
                if (Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0) sb.Append('_');
                else sb.Append(c);
            }
            string r = sb.ToString().Trim();
            return r.Length > 80 ? r.Substring(0, 80) : r;
        }

        public async Task<LyricsDocument> FetchAsync(string query, bool forceRefresh = false) {
            string clean = CleanSongQuery(query);
            if (string.IsNullOrWhiteSpace(clean)) return null;

            string safeName = SanitizeFile(clean);
            string yrcCache = Path.Combine(cacheDir, safeName + ".yrc");
            string lrcCache = Path.Combine(cacheDir, safeName + ".lrc");

            if (!forceRefresh) {
                if (File.Exists(yrcCache)) {
                    var doc = ParseYrc(File.ReadAllText(yrcCache, Encoding.UTF8), clean, "本地缓存(逐字)");
                    if (doc.Lines.Count > 0) return doc;
                }
                if (File.Exists(lrcCache)) {
                    var doc = ParseLrc(File.ReadAllText(lrcCache, Encoding.UTF8), clean, "本地缓存");
                    if (doc.Lines.Count > 0) return doc;
                }
            }

            // 1. Primary: QQ Music Official Public API (100% same timeline as QQ Music audio!)
            try {
                var qqDoc = await FetchFromQqMusicAsync(clean, lrcCache);
                if (qqDoc != null && qqDoc.Lines.Count > 0) return qqDoc;
            } catch {}

            // 2. Fallback: NetEase Cloud Music API (supports word-by-word YRC + LRC)
            try {
                var neDoc = await FetchFromNetEaseAsync(clean, yrcCache, lrcCache);
                if (neDoc != null && neDoc.Lines.Count > 0) return neDoc;
            } catch {}

            return null;
        }

        async Task<LyricsDocument> FetchFromQqMusicAsync(string query, string lrcCache) {
            string searchUrl = "https://c.y.qq.com/soso/fcgi-bin/client_search_cp?p=1&n=3&w=" + Uri.EscapeDataString(query) + "&format=json";
            var req1 = new HttpRequestMessage(HttpMethod.Get, searchUrl);
            req1.Headers.Referrer = new Uri("https://y.qq.com/");
            var resp1 = await http.SendAsync(req1);
            if (!resp1.IsSuccessStatusCode) return null;
            string sJson = await resp1.Content.ReadAsStringAsync();

            var ser = new JavaScriptSerializer();
            var root = ser.Deserialize<Dictionary<string, object>>(sJson);
            var data = root != null && root.ContainsKey("data") ? root["data"] as Dictionary<string, object> : null;
            var songObj = data != null && data.ContainsKey("song") ? data["song"] as Dictionary<string, object> : null;
            var list = songObj != null && songObj.ContainsKey("list") ? songObj["list"] as IList : null;
            if (list == null || list.Count == 0) return null;

            var first = list[0] as Dictionary<string, object>;
            if (first == null || !first.ContainsKey("songmid")) return null;
            string mid = first["songmid"].ToString();
            string songName = first.ContainsKey("songname") ? first["songname"].ToString() : query;
            double dur = first.ContainsKey("interval") ? Convert.ToDouble(first["interval"]) : 0;
            string artist = "";
            if (first.ContainsKey("singer") && first["singer"] is IList) {
                var singers = (IList)first["singer"];
                if (singers.Count > 0 && singers[0] is Dictionary<string, object>) {
                    var sg = (Dictionary<string, object>)singers[0];
                    if (sg.ContainsKey("name")) artist = sg["name"].ToString();
                }
            }

            string lyrUrl = "https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid=" + Uri.EscapeDataString(mid) + "&format=json&nobase64=1";
            var req2 = new HttpRequestMessage(HttpMethod.Get, lyrUrl);
            req2.Headers.Referrer = new Uri("https://y.qq.com/");
            var resp2 = await http.SendAsync(req2);
            if (!resp2.IsSuccessStatusCode) return null;
            string lJson = await resp2.Content.ReadAsStringAsync();

            var lRoot = ser.Deserialize<Dictionary<string, object>>(lJson);
            if (lRoot == null || !lRoot.ContainsKey("lyric") || lRoot["lyric"] == null) return null;
            string rawLrc = WebUtility.HtmlDecode(lRoot["lyric"].ToString());
            if (string.IsNullOrWhiteSpace(rawLrc)) return null;

            try { File.WriteAllText(lrcCache, rawLrc, new UTF8Encoding(false)); } catch {}
            var doc = ParseLrc(rawLrc, query, "QQ音乐官方歌词");
            doc.Title = songName;
            doc.Artist = artist;
            if (dur > 0) doc.DurationSec = dur;
            return doc;
        }

        async Task<LyricsDocument> FetchFromNetEaseAsync(string query, string yrcCache, string lrcCache) {
            var req1 = new HttpRequestMessage(HttpMethod.Post, "https://music.163.com/api/cloudsearch/pc");
            req1.Headers.Referrer = new Uri("https://music.163.com/");
            req1.Content = new StringContent("s=" + Uri.EscapeDataString(query) + "&type=1&limit=3", Encoding.UTF8, "application/x-www-form-urlencoded");
            var resp1 = await http.SendAsync(req1);
            if (!resp1.IsSuccessStatusCode) return null;
            string sJson = await resp1.Content.ReadAsStringAsync();

            var ser = new JavaScriptSerializer();
            var root = ser.Deserialize<Dictionary<string, object>>(sJson);
            var res = root != null && root.ContainsKey("result") ? root["result"] as Dictionary<string, object> : null;
            var songs = res != null && res.ContainsKey("songs") ? res["songs"] as IList : null;
            if (songs == null || songs.Count == 0) return null;

            var first = songs[0] as Dictionary<string, object>;
            if (first == null || !first.ContainsKey("id")) return null;
            string id = first["id"].ToString();
            string songName = first.ContainsKey("name") ? first["name"].ToString() : query;
            double dur = first.ContainsKey("dt") ? Convert.ToDouble(first["dt"]) / 1000.0 : 0;
            string artist = "";
            if (first.ContainsKey("ar") && first["ar"] is IList) {
                var ars = (IList)first["ar"];
                if (ars.Count > 0 && ars[0] is Dictionary<string, object>) {
                    var a0 = (Dictionary<string, object>)ars[0];
                    if (a0.ContainsKey("name")) artist = a0["name"].ToString();
                }
            }

            var req2 = new HttpRequestMessage(HttpMethod.Get, "https://music.163.com/api/song/lyric?id=" + id + "&lv=1&yv=1&tv=0");
            req2.Headers.Referrer = new Uri("https://music.163.com/");
            var resp2 = await http.SendAsync(req2);
            if (!resp2.IsSuccessStatusCode) return null;
            string lJson = await resp2.Content.ReadAsStringAsync();

            var lRoot = ser.Deserialize<Dictionary<string, object>>(lJson);
            if (lRoot == null) return null;

            // Prefer word-by-word YRC if available
            if (lRoot.ContainsKey("yrc") && lRoot["yrc"] is Dictionary<string, object>) {
                var yrcObj = (Dictionary<string, object>)lRoot["yrc"];
                if (yrcObj.ContainsKey("lyric") && yrcObj["lyric"] != null) {
                    string rawYrc = yrcObj["lyric"].ToString();
                    var doc = ParseYrc(rawYrc, query, "网易云逐字歌词");
                    if (doc.Lines.Count > 0) {
                        try { File.WriteAllText(yrcCache, rawYrc, new UTF8Encoding(false)); } catch {}
                        doc.Title = songName; doc.Artist = artist; if (dur > 0) doc.DurationSec = dur;
                        return doc;
                    }
                }
            }
            if (lRoot.ContainsKey("lrc") && lRoot["lrc"] is Dictionary<string, object>) {
                var lrcObj = (Dictionary<string, object>)lRoot["lrc"];
                if (lrcObj.ContainsKey("lyric") && lrcObj["lyric"] != null) {
                    string rawLrc = lrcObj["lyric"].ToString();
                    var doc = ParseLrc(rawLrc, query, "网易云歌词");
                    if (doc.Lines.Count > 0) {
                        try { File.WriteAllText(lrcCache, rawLrc, new UTF8Encoding(false)); } catch {}
                        doc.Title = songName; doc.Artist = artist; if (dur > 0) doc.DurationSec = dur;
                        return doc;
                    }
                }
            }
            return null;
        }

        public static LyricsDocument ParseLrc(string raw, string query, string source) {
            var doc = new LyricsDocument { Query = query, Title = query, Source = source };
            var timeRx = new Regex(@"\[(\d{1,2}):(\d{2})(?:\.(\d{1,3}))?\]");
            foreach (string rawLine in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
                var matches = timeRx.Matches(rawLine);
                if (matches.Count == 0) continue;
                string text = timeRx.Replace(rawLine, "").Trim();
                if (string.IsNullOrEmpty(text)) continue;
                foreach (Match m in matches) {
                    int min = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                    int sec = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                    double frac = 0;
                    if (m.Groups[3].Success) {
                        string f = m.Groups[3].Value;
                        if (f.Length == 1) frac = int.Parse(f) / 10.0;
                        else if (f.Length == 2) frac = int.Parse(f) / 100.0;
                        else frac = int.Parse(f) / 1000.0;
                    }
                    doc.Lines.Add(new LyricLine { StartSec = min * 60.0 + sec + frac, Text = text });
                }
            }
            doc.Lines.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
            for (int i = 0; i < doc.Lines.Count; i++) {
                doc.Lines[i].EndSec = (i + 1 < doc.Lines.Count) ? doc.Lines[i + 1].StartSec : doc.Lines[i].StartSec + 5.0;
            }
            if (doc.Lines.Count > 0) doc.DurationSec = doc.Lines[doc.Lines.Count - 1].EndSec;
            return doc;
        }

        public static LyricsDocument ParseYrc(string raw, string query, string source) {
            var doc = new LyricsDocument { Query = query, Title = query, Source = source };
            var lineRx = new Regex(@"^\[(\d+),(\d+)\](.*)$");
            var wordRx = new Regex(@"\((\d+),(\d+),\d+\)([^\(]*)");
            foreach (string rawLine in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
                var lm = lineRx.Match(rawLine.Trim());
                if (!lm.Success) continue;
                double sSec = double.Parse(lm.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0;
                double dSec = double.Parse(lm.Groups[2].Value, CultureInfo.InvariantCulture) / 1000.0;
                string body = lm.Groups[3].Value;
                var words = new List<LyricWord>();
                var full = new StringBuilder();
                foreach (Match wm in wordRx.Matches(body)) {
                    double ws = double.Parse(wm.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0;
                    double wd = double.Parse(wm.Groups[2].Value, CultureInfo.InvariantCulture) / 1000.0;
                    string wt = wm.Groups[3].Value;
                    words.Add(new LyricWord { StartSec = ws, EndSec = ws + Math.Max(0.05, wd), Text = wt });
                    full.Append(wt);
                }
                string text = full.ToString().Trim();
                if (string.IsNullOrEmpty(text)) continue;
                doc.Lines.Add(new LyricLine { StartSec = sSec, EndSec = sSec + Math.Max(0.2, dSec), Text = text, Words = words });
            }
            doc.Lines.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
            if (doc.Lines.Count > 0) doc.DurationSec = doc.Lines[doc.Lines.Count - 1].EndSec;
            return doc;
        }
    }
}
