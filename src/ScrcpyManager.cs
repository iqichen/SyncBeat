using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SyncBeat {
    public class AdbDeviceInfo {
        public string Serial;
        public string Model;
        public bool IsWifi;
        public string DisplayName {
            get {
                string name = string.IsNullOrWhiteSpace(Model) ? Serial : Model;
                return name + (IsWifi ? "  (Wi-Fi)" : "  (USB)");
            }
        }
    }

    public class ScrcpyManager : IDisposable {
        readonly string adbExe;
        readonly string scrcpyExe;
        readonly object procLock = new object();
        Process scrcpyProc;
        public string ConnectedSerial { get; private set; }
        public string ConnectedModel { get; private set; }
        public uint ScrcpyPid { get; private set; }
        public bool IsVideoEnabled { get; private set; }

        public ScrcpyManager(string scrcpyDir) {
            adbExe = Path.Combine(scrcpyDir, "adb.exe");
            scrcpyExe = Path.Combine(scrcpyDir, "scrcpy.exe");
        }

        public bool Exists() { return File.Exists(adbExe) && File.Exists(scrcpyExe); }

        string RunAdb(string args, int timeoutMs = 5000) {
            try {
                var psi = new ProcessStartInfo(adbExe, args) {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                using (var p = Process.Start(psi)) {
                    string o = p.StandardOutput.ReadToEnd();
                    string e = p.StandardError.ReadToEnd();
                    p.WaitForExit(timeoutMs);
                    return (o + "\n" + e).Trim();
                }
            } catch (Exception ex) { return "ERR: " + ex.Message; }
        }

        public List<AdbDeviceInfo> ListOnlineDevices() {
            var list = new List<AdbDeviceInfo>();
            if (!Exists()) return list;
            string txt = RunAdb("devices -l", 4000);
            foreach (string line in txt.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
                var m = Regex.Match(line, @"^(\S+)\s+device\b(.*)$");
                if (!m.Success) continue;
                string serial = m.Groups[1].Value;
                string rest = m.Groups[2].Value;
                string model = "";
                var mm = Regex.Match(rest, @"model:(\S+)");
                if (mm.Success) model = mm.Groups[1].Value.Replace('_', ' ').Trim();
                bool isWifi = Regex.IsMatch(serial, @"^\d+\.\d+\.\d+\.\d+:\d+$") || serial.IndexOf("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase) >= 0;
                list.Add(new AdbDeviceInfo { Serial = serial, Model = model, IsWifi = isWifi });
            }
            return list;
        }

        public string GetModelForSerial(string serial) {
            if (string.IsNullOrWhiteSpace(serial)) return "";
            foreach (var d in ListOnlineDevices()) {
                if (string.Equals(d.Serial, serial, StringComparison.OrdinalIgnoreCase)) {
                    return string.IsNullOrWhiteSpace(d.Model) ? serial : d.Model;
                }
            }
            return serial;
        }

        void GetDevices(out List<string> usb, out List<string> wifi) {
            usb = new List<string>(); wifi = new List<string>();
            foreach (var d in ListOnlineDevices()) {
                if (d.IsWifi) wifi.Add(d.Serial);
                else usb.Add(d.Serial);
            }
        }

        public string TryConnectAddress(string addr, out string msg) {
            msg = "";
            if (string.IsNullOrWhiteSpace(addr)) { msg = "地址为空"; return ""; }
            addr = addr.Trim();
            if (!Regex.IsMatch(addr, @":\d+$")) addr += ":5555";
            string res = RunAdb("connect " + addr, 5000);
            msg = res;
            if (res.IndexOf("connected to", StringComparison.OrdinalIgnoreCase) >= 0 ||
                res.IndexOf("already connected", StringComparison.OrdinalIgnoreCase) >= 0) {
                ConnectedSerial = addr;
                return addr;
            }
            return "";
        }

        public bool IsRunning() {
            lock (procLock) {
                try { return scrcpyProc != null && !scrcpyProc.HasExited; } catch { return false; }
            }
        }

        public string TryMdnsAutoConnect(out string msg) {
            msg = "";
            string txt = RunAdb("mdns services", 3000);
            foreach (string line in txt.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
                if (line.IndexOf("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase) < 0) continue;
                var m = Regex.Match(line, @"(\d+\.\d+\.\d+\.\d+:\d+)");
                if (m.Success) {
                    string addr = m.Groups[1].Value;
                    string cmsg;
                    string ok = TryConnectAddress(addr, out cmsg);
                    if (!string.IsNullOrEmpty(ok)) {
                        msg = "无线已自动连接 " + ok;
                        return ok;
                    }
                }
            }
            return "";
        }

        public string AutoConnect(string savedAddress, out string statusMsg) {
            statusMsg = "";
            if (!Exists()) { statusMsg = "未找到 scrcpy.exe"; return ""; }
            RunAdb("start-server", 4000);

            List<string> usb, wifi;
            GetDevices(out usb, out wifi);
            if (wifi.Count > 0) {
                // Prefer last user-selected device if online, else IP:port, else first mDNS serial
                string pick = null;
                if (!string.IsNullOrWhiteSpace(savedAddress)) {
                    foreach (var w in wifi) {
                        if (string.Equals(w, savedAddress, StringComparison.OrdinalIgnoreCase)) { pick = w; break; }
                    }
                }
                if (pick == null) {
                    pick = wifi[0];
                    foreach (var w in wifi) if (Regex.IsMatch(w, @"^\d+\.\d+\.\d+\.\d+:\d+$")) { pick = w; break; }
                }
                ConnectedSerial = pick;
                ConnectedModel = GetModelForSerial(pick);
                statusMsg = "无线已连接 " + ConnectedModel;
                return ConnectedSerial;
            }
            string mdnsMsg;
            string mdnsOk = TryMdnsAutoConnect(out mdnsMsg);
            if (!string.IsNullOrEmpty(mdnsOk)) {
                statusMsg = mdnsMsg;
                return mdnsOk;
            }
            if (usb.Count > 0) {
                string u = usb[0];
                string route = RunAdb("-s " + u + " shell ip route", 3000);
                var m = Regex.Match(route, @"src\s+(\d+\.\d+\.\d+\.\d+)");
                if (m.Success) {
                    string ip = m.Groups[1].Value;
                    RunAdb("-s " + u + " tcpip 5555", 4000);
                    Thread.Sleep(1200);
                    string cmsg;
                    string ok = TryConnectAddress(ip + ":5555", out cmsg);
                    if (!string.IsNullOrEmpty(ok)) {
                        statusMsg = "USB 已切无线: " + ok;
                        return ok;
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(savedAddress)) {
                string cmsg;
                string ok = TryConnectAddress(savedAddress, out cmsg);
                if (!string.IsNullOrEmpty(ok)) {
                    statusMsg = "无线已重连 " + ok;
                    return ok;
                }
            }
            statusMsg = "等待手机开启「无线调试」...";
            return "";
        }

        public bool StartScrcpy(string serial, bool withVideo, out string statusMsg) {
            lock (procLock) {
                StopScrcpyInternal();
                statusMsg = "";
                if (string.IsNullOrWhiteSpace(serial) || !Exists()) { statusMsg = "无可用设备"; return false; }

                IsVideoEnabled = withVideo;
                string args;
                if (withVideo) {
                    args = string.Format("-s {0} --video-codec=h265 --max-size=1280 --max-fps=60 --video-bit-rate=4M --video-buffer=16 --audio-source=output --audio-codec=opus --audio-bit-rate=64K --audio-buffer=35 --stay-awake --window-title=\"声拍 SyncBeat 投屏\"", serial);
                } else {
                    // Audio timecode ONLY: --no-video --no-window -> completely invisible background process!
                    args = string.Format("-s {0} --no-video --no-window --no-control --audio-source=output --audio-codec=opus --audio-bit-rate=64K --audio-buffer=35", serial);
                }

                try {
                    var psi = new ProcessStartInfo(scrcpyExe, args) {
                        UseShellExecute = false,
                        CreateNoWindow = !withVideo,
                        WindowStyle = withVideo ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden
                    };
                    scrcpyProc = Process.Start(psi);
                    try { scrcpyProc.PriorityClass = ProcessPriorityClass.High; } catch {}
                    Thread.Sleep(1000);
                    if (scrcpyProc.HasExited && withVideo) {
                        // Fallback to h264 if h265 failed
                        args = args.Replace("--video-codec=h265", "--video-codec=h264");
                        psi.Arguments = args;
                        scrcpyProc = Process.Start(psi);
                        try { scrcpyProc.PriorityClass = ProcessPriorityClass.High; } catch {}
                        Thread.Sleep(900);
                    }
                    if (scrcpyProc != null && !scrcpyProc.HasExited) {
                        ScrcpyPid = (uint)scrcpyProc.Id;
                        ConnectedSerial = serial;
                        ConnectedModel = GetModelForSerial(serial);
                        statusMsg = withVideo ? "已开启带画面投屏 + 音频时间码" : "已开启纯音频时间码 (64K 超低占用)";
                        return true;
                    }
                    statusMsg = "scrcpy 启动后提前退出";
                    return false;
                } catch (Exception ex) {
                    statusMsg = "scrcpy 启动失败: " + ex.Message;
                    return false;
                }
            }
        }

        void StopScrcpyInternal() {
            if (scrcpyProc != null) {
                try { if (!scrcpyProc.HasExited) scrcpyProc.Kill(); } catch {}
                try { scrcpyProc.Dispose(); } catch {}
                scrcpyProc = null;
            }
            ScrcpyPid = 0;
        }

        public void StopScrcpy() {
            lock (procLock) { StopScrcpyInternal(); }
        }

        public void Dispose() { StopScrcpy(); }
    }
}
