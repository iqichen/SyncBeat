using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SyncBeat {
    public struct EngineSnapshot {
        public string State;       // WAITING / LISTENING / SEARCHING / LOCKED / QQ_BEHIND / PHONE_ON / QQ_DIRECT
        public string Alert;
        public string OutDevice;
        public string SinkDevice;
        public bool RoutingWarning;
        public string RoutingWarningText;
        public float PhoneRms;
        public float QqRms;
        public double QqLeadSec;
        public double LeadMs;
        public double ActiveDelaySec;
        public double Corr;
        public int ManualMode;     // 0=Auto, 1=QQDirect, 2=PhoneOn
        public double SongTimeSec; // Exact audio time currently playing to TV speakers
        public double SongTimeNudgeSec;
        public bool IsPlayingAudio;
    }

    public class AudioSyncEngine : IDisposable {
        // =====================================================================
        // 1. WASAPI, Process Loopback, MMCSS & Win32 Interop
        // =====================================================================
        const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = "VAD\\Process_Loopback";
        const int AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1;
        const int PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0;

        const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000u;
        const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000u;
        const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000u;
        const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000u;

        [StructLayout(LayoutKind.Sequential)] struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS { public uint TargetProcessId; public int ProcessLoopbackMode; }
        [StructLayout(LayoutKind.Sequential)] struct AUDIOCLIENT_ACTIVATION_PARAMS { public int ActivationType; public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams; }
        [StructLayout(LayoutKind.Explicit)] struct PROPVARIANT_BLOB { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public uint cbSize; [FieldOffset(16)] public IntPtr pBlobData; }
        [StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid fmtid; public uint pid; }
        [StructLayout(LayoutKind.Explicit)] struct PROPVARIANT { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public IntPtr p; }
        [StructLayout(LayoutKind.Sequential)] struct WAVEFORMATEX { public ushort wFormatTag, nChannels; public uint nSamplesPerSec, nAvgBytesPerSec; public ushort nBlockAlign, wBitsPerSample, cbSize; }

        [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IAgileObject {}
        [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IActivateAudioInterfaceCompletionHandler { [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op); }
        [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IActivateAudioInterfaceAsyncOperation { [PreserveSig] int GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object obj); }
        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IMMDeviceEnumerator {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection ppDevices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
        }
        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IMMDeviceCollection { [PreserveSig] int GetCount(out uint pcDevices); [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice); }
        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IMMDevice {
            [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
            [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }
        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IPropertyStore {
            [PreserveSig] int GetCount(out uint cProps); [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey); [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        }
        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IAudioEndpointVolume {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify); [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify); [PreserveSig] int GetChannelCount(out uint n);
            [PreserveSig] int SetMasterVolumeLevel(float l, ref Guid g); [PreserveSig] int SetMasterVolumeLevelScalar(float l, ref Guid g); [PreserveSig] int GetMasterVolumeLevel(out float l); [PreserveSig] int GetMasterVolumeLevelScalar(out float l);
            [PreserveSig] int SetChannelVolumeLevel(uint c, float l, ref Guid g); [PreserveSig] int SetChannelVolumeLevelScalar(uint c, float l, ref Guid g); [PreserveSig] int GetChannelVolumeLevel(uint c, out float l); [PreserveSig] int GetChannelVolumeLevelScalar(uint c, out float l);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid g); [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }
        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IAudioSessionManager2 {
            [PreserveSig] int GetAudioSessionControl(IntPtr g, uint f, out IntPtr c); [PreserveSig] int GetSimpleAudioVolume(IntPtr g, uint f, out IntPtr v); [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator e);
        }
        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IAudioSessionEnumerator { [PreserveSig] int GetCount(out int c); [PreserveSig] int GetSession(int i, out IAudioSessionControl s); }
        [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IAudioSessionControl {
            [PreserveSig] int GetState(out int s); [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string n); [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string v, ref Guid g);
            [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string p); [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string v, ref Guid g);
            [PreserveSig] int GetGroupingParam(out Guid g); [PreserveSig] int SetGroupingParam(ref Guid o, ref Guid g); [PreserveSig] int RegisterAudioSessionNotification(IntPtr n); [PreserveSig] int UnregisterAudioSessionNotification(IntPtr n);
        }
        [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IAudioSessionControl2 : IAudioSessionControl {
            [PreserveSig] new int GetState(out int s); [PreserveSig] new int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string n); [PreserveSig] new int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string v, ref Guid g);
            [PreserveSig] new int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string p); [PreserveSig] new int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string v, ref Guid g);
            [PreserveSig] new int GetGroupingParam(out Guid g); [PreserveSig] new int SetGroupingParam(ref Guid o, ref Guid g); [PreserveSig] new int RegisterAudioSessionNotification(IntPtr n); [PreserveSig] new int UnregisterAudioSessionNotification(IntPtr n);
            [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string s); [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string s);
            [PreserveSig] int GetProcessId(out uint pid); [PreserveSig] int IsSystemSoundsSession(); [PreserveSig] int SetDuckingPreference(bool optOut);
        }
        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IAudioClient {
            [PreserveSig] int Initialize(int sm, uint fl, long dur, long per, IntPtr fmt, IntPtr guid); [PreserveSig] int GetBufferSize(out uint n); [PreserveSig] int GetStreamLatency(out long l); [PreserveSig] int GetCurrentPadding(out uint p);
            [PreserveSig] int IsFormatSupported(int sm, IntPtr fmt, out IntPtr cm); [PreserveSig] int GetMixFormat(out IntPtr fmt); [PreserveSig] int GetDevicePeriod(out long d, out long m);
            [PreserveSig] int Start(); [PreserveSig] int Stop(); [PreserveSig] int Reset(); [PreserveSig] int SetEventHandle(IntPtr h); [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }
        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IAudioCaptureClient { [PreserveSig] int GetBuffer(out IntPtr d, out uint n, out uint f, out ulong p, out ulong q); [PreserveSig] int ReleaseBuffer(uint n); [PreserveSig] int GetNextPacketSize(out uint n); }
        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IAudioRenderClient { [PreserveSig] int GetBuffer(uint n, out IntPtr d); [PreserveSig] int ReleaseBuffer(uint n, uint f); }
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator {}

        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
        static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, [In] ref Guid riid, IntPtr ap, IActivateAudioInterfaceCompletionHandler h, out IActivateAudioInterfaceAsyncOperation op);
        [DllImport("winmm.dll", ExactSpelling = true)] static extern uint timeBeginPeriod(uint uPeriod);
        [DllImport("winmm.dll", ExactSpelling = true)] static extern uint timeEndPeriod(uint uPeriod);
        [DllImport("avrt.dll", CharSet = CharSet.Unicode)] static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);
        [DllImport("avrt.dll")] static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc f, IntPtr l);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject {
            public AutoResetEvent Done = new AutoResetEvent(false);
            public int Hr; public object Result;
            public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op) { op.GetActivateResult(out Hr, out Result); Done.Set(); return 0; }
        }

        public class DeviceInfo {
            public string Id; public string Name; public bool IsDefault;
            public List<string> ActiveApps = new List<string>();
            public List<string> InactiveApps = new List<string>();
            public Dictionary<string, uint> AppPids = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        }

        static string GetFriendlyName(IMMDevice dev) {
            IPropertyStore ps;
            if (dev.OpenPropertyStore(0, out ps) < 0 || ps == null) return "(unknown)";
            var key = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
            PROPVARIANT pv;
            if (ps.GetValue(ref key, out pv) < 0) return "(unknown)";
            return pv.vt == 31 ? Marshal.PtrToStringUni(pv.p) : "(unknown)";
        }

        public static List<DeviceInfo> EnumRenderDevices() {
            var list = new List<DeviceInfo>();
            var en = (IMMDeviceEnumerator)(new MMDeviceEnumerator());
            IMMDevice defDev = null; string defId = "";
            if (en.GetDefaultAudioEndpoint(0, 0, out defDev) == 0 && defDev != null) defDev.GetId(out defId);
            IMMDeviceCollection col;
            if (en.EnumAudioEndpoints(0, 1, out col) < 0 || col == null) return list;
            uint cnt; col.GetCount(out cnt);
            for (uint i = 0; i < cnt; i++) {
                IMMDevice d; col.Item(i, out d);
                string id; d.GetId(out id);
                var info = new DeviceInfo { Id = id, Name = GetFriendlyName(d), IsDefault = (id == defId) };
                try {
                    Guid mgrGuid = typeof(IAudioSessionManager2).GUID; object mgrObj;
                    if (d.Activate(ref mgrGuid, 23, IntPtr.Zero, out mgrObj) == 0 && mgrObj != null) {
                        var mgr = (IAudioSessionManager2)mgrObj; IAudioSessionEnumerator se;
                        if (mgr.GetSessionEnumerator(out se) == 0 && se != null) {
                            int sc; se.GetCount(out sc);
                            for (int s = 0; s < sc; s++) {
                                IAudioSessionControl ctrl; se.GetSession(s, out ctrl);
                                var ctrl2 = ctrl as IAudioSessionControl2;
                                if (ctrl2 == null) continue;
                                int state; ctrl2.GetState(out state);
                                uint pid; ctrl2.GetProcessId(out pid);
                                if (pid == 0) continue;
                                string pname = "";
                                try { pname = Process.GetProcessById((int)pid).ProcessName; } catch { continue; }
                                if (state == 1) { if (!info.ActiveApps.Contains(pname)) info.ActiveApps.Add(pname); info.AppPids[pname] = pid; }
                                else if (state == 0) { if (!info.InactiveApps.Contains(pname)) info.InactiveApps.Add(pname); if (!info.AppPids.ContainsKey(pname)) info.AppPids[pname] = pid; }
                            }
                        }
                    }
                } catch {}
                list.Add(info);
            }
            return list;
        }

        public static string DetectQqMusicTitle() {
            var pids = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName("QQMusic")) pids.Add((uint)p.Id);
            if (pids.Count == 0) return "";
            string best = "";
            EnumWindows((h, l) => {
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (!pids.Contains(pid)) return true;
                var sb = new StringBuilder(256);
                if (GetWindowText(h, sb, 256) > 0) {
                    string t = sb.ToString().Trim();
                    // QQMusic main player window title is typically "SongName - Artist"
                    if (t.Contains(" - ") && !t.Equals("QQ音乐", StringComparison.OrdinalIgnoreCase)) {
                        best = t;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);
            return best;
        }

        static IAudioClient CreateProcessLoopback(uint pid) {
            var ap = new AUDIOCLIENT_ACTIVATION_PARAMS {
                ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
                ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS { TargetProcessId = pid, ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE }
            };
            int apSize = Marshal.SizeOf(typeof(AUDIOCLIENT_ACTIVATION_PARAMS));
            IntPtr apPtr = Marshal.AllocHGlobal(apSize); Marshal.StructureToPtr(ap, apPtr, false);
            var pv = new PROPVARIANT_BLOB { vt = 65, cbSize = (uint)apSize, pBlobData = apPtr };
            IntPtr pvPtr = Marshal.AllocHGlobal(24); Marshal.StructureToPtr(pv, pvPtr, false);
            var handler = new CompletionHandler(); Guid iid = typeof(IAudioClient).GUID; IActivateAudioInterfaceAsyncOperation op;
            int hr = ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, ref iid, pvPtr, handler, out op);
            if (hr < 0) { Marshal.FreeHGlobal(pvPtr); Marshal.FreeHGlobal(apPtr); throw new Exception(string.Format("ActivateAudioInterfaceAsync HR=0x{0:X8}", hr)); }
            if (!handler.Done.WaitOne(3000)) { Marshal.FreeHGlobal(pvPtr); Marshal.FreeHGlobal(apPtr); throw new Exception("ActivateAudioInterfaceAsync timeout"); }
            Marshal.FreeHGlobal(pvPtr); Marshal.FreeHGlobal(apPtr);
            if (handler.Hr < 0 || handler.Result == null) throw new Exception(string.Format("ActivateCompleted HR=0x{0:X8}", handler.Hr));
            return (IAudioClient)handler.Result;
        }

        // =====================================================================
        // 2. 200fps 8-Band Log-Spectrum DSP Engine (Zero-GC MatchScratch)
        // =====================================================================
        public const int SR = 48000;
        public const int DECIM = 2;
        public const int ANA_SR = SR / DECIM;
        public const int FFT_WIN = 512;
        public const int HOP_ANA = 120;
        public const int HOP_SR = HOP_ANA * DECIM;
        public const int FPS = SR / HOP_SR; // 200 fps
        public const int NUM_BANDS = 8;
        public const float ACTIVE_RMS_THRES = 0.0004f;

        static readonly float[] HannWin = BuildHann(FFT_WIN);
        static readonly int[] BandEdges = BuildBandEdges();

        static float[] BuildHann(int n) {
            float[] w = new float[n];
            for (int i = 0; i < n; i++) w[i] = 0.5f * (1.0f - (float)Math.Cos(2.0 * Math.PI * i / (n - 1)));
            return w;
        }

        static int[] BuildBandEdges() {
            double[] freqs = new double[] { 60, 140, 260, 480, 900, 1650, 3000, 5200, 8000 };
            int[] bins = new int[freqs.Length];
            for (int i = 0; i < freqs.Length; i++) bins[i] = Math.Max(1, Math.Min(FFT_WIN / 2, (int)Math.Round(freqs[i] * FFT_WIN / ANA_SR)));
            return bins;
        }

        public static void Fft(double[] re, double[] im, int n, bool inverse) {
            for (int i = 1, j = 0; i < n; i++) {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { double tr = re[i]; re[i] = re[j]; re[j] = tr; double ti = im[i]; im[i] = im[j]; im[j] = ti; }
            }
            for (int len = 2; len <= n; len <<= 1) {
                double ang = 2.0 * Math.PI / len * (inverse ? 1.0 : -1.0);
                double wlenR = Math.Cos(ang), wlenI = Math.Sin(ang);
                int half = len >> 1;
                for (int i = 0; i < n; i += len) {
                    double wR = 1.0, wI = 0.0;
                    for (int j = 0; j < half; j++) {
                        double uR = re[i + j], uI = im[i + j];
                        double vR = re[i + j + half] * wR - im[i + j + half] * wI;
                        double vI = re[i + j + half] * wI + im[i + j + half] * wR;
                        re[i + j] = uR + vR; im[i + j] = uI + vI;
                        re[i + j + half] = uR - vR; im[i + j + half] = uI - vI;
                        double nR = wR * wlenR - wI * wlenI; wI = wR * wlenI + wI * wlenR; wR = nR;
                    }
                }
            }
            if (inverse) { double invN = 1.0 / n; for (int i = 0; i < n; i++) { re[i] *= invN; im[i] *= invN; } }
        }

        public class MatchScratch {
            public double[] hR = new double[8192], hI = new double[8192];
            public double[] nR = new double[8192], nI = new double[8192];
            public double[] sumCorr = new double[5120];
            public double[] prefSum = new double[5120], prefSq = new double[5120];
            public int[] prefActive = new int[5120];
            public bool[] posAllowed = new bool[5120];
            public void Ensure(int fftN, int L) {
                if (hR.Length < fftN) { hR = new double[fftN]; hI = new double[fftN]; nR = new double[fftN]; nI = new double[fftN]; }
                if (prefSum.Length <= L) { prefSum = new double[L + 64]; prefSq = new double[L + 64]; prefActive = new int[L + 64]; sumCorr = new double[L + 64]; posAllowed = new bool[L + 64]; }
            }
        }

        public class FeatureStream {
            public readonly int CapFrames;
            public readonly float[,] Bands;
            public readonly float[] Rms;
            public long WriteFrame = 0;
            public long ContigStartFrame = 0;
            public double LastWallTime = 0.0;
            public float RecentRms = 0f;

            float[] anaBuf = new float[FFT_WIN];
            int anaFill = 0; int decCnt = 0; float decAcc = 0f;
            double[] fftR = new double[FFT_WIN], fftI = new double[FFT_WIN];
            public readonly object SyncRoot = new object();

            public FeatureStream(int seconds) {
                CapFrames = seconds * FPS;
                Bands = new float[NUM_BANDS, CapFrames];
                Rms = new float[CapFrames];
            }

            public void PushMono48k(float[] mono, int count, double wallTimeEnd) {
                if (count <= 0) return;
                lock (SyncRoot) {
                    double duration = (double)count / SR;
                    if (LastWallTime > 0 && Math.Abs(wallTimeEnd - (LastWallTime + duration)) > 0.120) {
                        ContigStartFrame = WriteFrame; anaFill = 0; decCnt = 0; decAcc = 0f;
                    }
                    LastWallTime = wallTimeEnd;
                    double sumSq = 0;
                    for (int i = 0; i < count; i++) {
                        float s = mono[i]; sumSq += s * s; decAcc += s;
                        if (++decCnt == DECIM) {
                            float d = decAcc * (1.0f / DECIM); decAcc = 0f; decCnt = 0;
                            if (anaFill < FFT_WIN) anaBuf[anaFill++] = d;
                            if (anaFill == FFT_WIN) {
                                EmitFrame();
                                Array.Copy(anaBuf, HOP_ANA, anaBuf, 0, FFT_WIN - HOP_ANA);
                                anaFill = FFT_WIN - HOP_ANA;
                            }
                        }
                    }
                    RecentRms = (float)Math.Sqrt(sumSq / count);
                }
            }

            void EmitFrame() {
                double eSum = 0;
                for (int i = 0; i < FFT_WIN; i++) { float x = anaBuf[i]; eSum += x * x; fftR[i] = x * HannWin[i]; fftI[i] = 0.0; }
                Fft(fftR, fftI, FFT_WIN, false);
                int idx = (int)(WriteFrame % CapFrames);
                Rms[idx] = (float)Math.Sqrt(eSum / FFT_WIN);
                for (int b = 0; b < NUM_BANDS; b++) {
                    int lo = BandEdges[b], hi = BandEdges[b + 1];
                    double p = 0;
                    for (int k = lo; k < hi; k++) p += fftR[k] * fftR[k] + fftI[k] * fftI[k];
                    Bands[b, idx] = (float)Math.Log(1e-5 + p / Math.Max(1, hi - lo));
                }
                WriteFrame++;
            }

            public int SnapshotInto(int maxFrames, float[,] outBands, float[] outRms, out double wallTime) {
                lock (SyncRoot) {
                    wallTime = LastWallTime;
                    long avail = Math.Min(WriteFrame - ContigStartFrame, Math.Min(CapFrames - 4, maxFrames));
                    if (avail <= 0) return 0;
                    int n = (int)avail; long start = WriteFrame - n;
                    for (int i = 0; i < n; i++) {
                        int idx = (int)((start + i) % CapFrames);
                        outRms[i] = Rms[idx];
                        for (int b = 0; b < NUM_BANDS; b++) outBands[b, i] = Bands[b, idx];
                    }
                    return n;
                }
            }
        }

        public struct MatchResult { public bool Valid; public double AgeSec, Corr, ZScore, Margin; }

        public static int CountTailActiveFrames(float[] rms, int len) {
            int silentRun = 0, start = 0, gapLimit = FPS / 5;
            for (int i = len - 1; i >= 0; i--) {
                if (rms[i] < ACTIVE_RMS_THRES) {
                    silentRun++;
                    if (silentRun >= gapLimit) { start = i + silentRun; break; }
                } else silentRun = 0;
            }
            if (silentRun >= gapLimit && start == 0) return 0;
            while (start < len && rms[start] < ACTIVE_RMS_THRES) start++;
            return Math.Max(0, len - start);
        }

        public static MatchResult MatchFeatures(float[,] hay, float[] hayRms, int L, float[,] needle, int needleOff, int M, MatchScratch sc) {
            var res = new MatchResult { Valid = false };
            if (L < M + 6 || M < 50) return res;
            int validCount = L - M + 1;
            int fftN = 1; while (fftN < L + M) fftN <<= 1;
            sc.Ensure(fftN, L);

            int allowedTotal = 0;
            if (hayRms != null) {
                sc.prefActive[0] = 0;
                for (int i = 0; i < L; i++) sc.prefActive[i + 1] = sc.prefActive[i] + (hayRms[i] >= ACTIVE_RMS_THRES ? 1 : 0);
                int minActive = (int)(M * 0.80);
                for (int p = 0; p < validCount; p++) {
                    bool ok = (sc.prefActive[p + M] - sc.prefActive[p]) >= minActive;
                    sc.posAllowed[p] = ok;
                    if (ok) allowedTotal++;
                }
            } else {
                for (int p = 0; p < validCount; p++) sc.posAllowed[p] = true;
                allowedTotal = validCount;
            }
            if (allowedTotal < 6) return res;

            Array.Clear(sc.sumCorr, 0, validCount);
            int activeBands = 0;
            for (int b = 0; b < NUM_BANDS; b++) {
                double nMean = 0;
                for (int i = 0; i < M; i++) nMean += needle[b, needleOff + i];
                nMean /= M;
                double nVar = 0;
                for (int i = 0; i < M; i++) { double v = needle[b, needleOff + i] - nMean; nVar += v * v; }
                if (nVar < 1e-6) continue;
                double nStdInv = 1.0 / Math.Sqrt(nVar);
                activeBands++;

                sc.prefSum[0] = 0; sc.prefSq[0] = 0;
                for (int i = 0; i < L; i++) { double v = hay[b, i]; sc.prefSum[i + 1] = sc.prefSum[i] + v; sc.prefSq[i + 1] = sc.prefSq[i] + v * v; }

                Array.Clear(sc.hR, 0, fftN); Array.Clear(sc.hI, 0, fftN);
                Array.Clear(sc.nR, 0, fftN); Array.Clear(sc.nI, 0, fftN);
                for (int i = 0; i < L; i++) sc.hR[i] = hay[b, i];
                for (int i = 0; i < M; i++) sc.nR[M - 1 - i] = (needle[b, needleOff + i] - nMean) * nStdInv;

                Fft(sc.hR, sc.hI, fftN, false);
                Fft(sc.nR, sc.nI, fftN, false);
                for (int k = 0; k < fftN; k++) {
                    double re = sc.hR[k] * sc.nR[k] - sc.hI[k] * sc.nI[k];
                    double im = sc.hR[k] * sc.nI[k] + sc.hI[k] * sc.nR[k];
                    sc.hR[k] = re; sc.hI[k] = im;
                }
                Fft(sc.hR, sc.hI, fftN, true);

                for (int p = 0; p < validCount; p++) {
                    if (!sc.posAllowed[p]) continue;
                    double dot = sc.hR[p + M - 1];
                    double s1 = sc.prefSum[p + M] - sc.prefSum[p];
                    double s2 = sc.prefSq[p + M] - sc.prefSq[p];
                    double hVar = s2 - (s1 * s1) / M;
                    if (hVar > 1e-6) sc.sumCorr[p] += dot / Math.Sqrt(hVar);
                }
            }
            if (activeBands < 4) return res;

            double bestVal = -2.0; int bestPos = -1;
            for (int p = 0; p < validCount; p++) {
                if (!sc.posAllowed[p]) { sc.sumCorr[p] = -2.0; continue; }
                double c = sc.sumCorr[p] / activeBands; sc.sumCorr[p] = c;
                if (c > bestVal) { bestVal = c; bestPos = p; }
            }
            if (bestPos < 0) return res;

            double slSum = 0, slSq = 0, secondBest = -2.0; int slCnt = 0;
            int excl = (int)(0.15 * FPS);
            for (int p = 0; p < validCount; p++) {
                if (!sc.posAllowed[p] || Math.Abs(p - bestPos) <= excl) continue;
                double v = sc.sumCorr[p];
                if (v > secondBest) secondBest = v;
                slSum += v; slSq += v * v; slCnt++;
            }
            double z = (slCnt > 12) ? (bestVal - slSum / slCnt) / Math.Sqrt(Math.Max(1e-9, slSq / slCnt - (slSum / slCnt) * (slSum / slCnt))) : bestVal * 10.0;
            double margin = (secondBest > -1.5) ? (bestVal - secondBest) : bestVal;

            double subPos = bestPos;
            if (bestPos > 0 && bestPos < validCount - 1 && sc.posAllowed[bestPos - 1] && sc.posAllowed[bestPos + 1]) {
                double y0 = sc.sumCorr[bestPos - 1], y1 = sc.sumCorr[bestPos], y2 = sc.sumCorr[bestPos + 1];
                double denom = y0 - 2.0 * y1 + y2;
                if (Math.Abs(denom) > 1e-9) { double d = 0.5 * (y0 - y2) / denom; if (d > -0.5 && d < 0.5) subPos += d; }
            }

            res.Valid = true;
            res.AgeSec = (L - (subPos + M)) / (double)FPS;
            res.Corr = bestVal; res.ZScore = z; res.Margin = margin;
            return res;
        }

        public static double DirectLocalCorr(float[,] hay, int L, float[,] needle, int needleOff, int M, double expectedAgeSec) {
            int center = (int)Math.Round(L - M - expectedAgeSec * FPS);
            int rad = (int)(0.12 * FPS);
            int lo = Math.Max(0, center - rad), hi = Math.Min(L - M, center + rad);
            if (lo > hi || M < 50) return 0;
            double best = -2.0;
            for (int p = lo; p <= hi; p += 2) {
                double total = 0; int bands = 0;
                for (int b = 0; b < NUM_BANDS; b++) {
                    double mN = 0, mH = 0;
                    for (int i = 0; i < M; i++) { mN += needle[b, needleOff + i]; mH += hay[b, p + i]; }
                    mN /= M; mH /= M;
                    double dot = 0, vN = 0, vH = 0;
                    for (int i = 0; i < M; i++) {
                        double dn = needle[b, needleOff + i] - mN, dh = hay[b, p + i] - mH;
                        dot += dn * dh; vN += dn * dn; vH += dh * dh;
                    }
                    if (vN > 1e-6 && vH > 1e-6) { total += dot / Math.Sqrt(vN * vH); bands++; }
                }
                if (bands >= 4) { double c = total / bands; if (c > best) best = c; }
            }
            return best > -1.5 ? best : 0;
        }

        public static bool RunSelfTest() {
            Console.WriteLine("=== SyncBeat 200fps DSP Self-Test ===");
            var rng = new Random(42); var sc = new MatchScratch();
            int N = 18 * SR; float[] master = new float[N];
            double[] roots = new double[] { 130.81, 146.83, 164.81, 174.61, 196.00, 164.81, 146.83, 130.81, 196.00 };
            for (int i = 0; i < N; i++) {
                double t = (double)i / SR;
                double f0 = roots[Math.Min(roots.Length - 1, (int)(t / 2.0))];
                double pad = 0.20 * Math.Sin(2 * Math.PI * f0 * t) + 0.14 * Math.Sin(2 * Math.PI * f0 * 1.25 * t)
                           + 0.12 * Math.Sin(2 * Math.PI * f0 * 1.5 * t) + 0.08 * Math.Sin(2 * Math.PI * f0 * 2.0 * t + 0.5 * Math.Sin(5.0 * t));
                double bp = t % 0.5;
                double kick = 0.35 * Math.Exp(-bp * 28.0) * (((int)(t * 2) % 3 == 0) ? 1.0 : 0.55) * Math.Sin(2 * Math.PI * (55.0 + 90.0 * Math.Exp(-bp * 35.0)) * bp);
                double op = (t + 0.25) % 0.5;
                double hat = 0.15 * Math.Exp(-op * 45.0) * (rng.NextDouble() * 2.0 - 1.0);
                master[i] = (float)(pad + kick + hat);
            }
            float[,] hb = new float[NUM_BANDS, 24 * FPS], pb = new float[NUM_BANDS, 14 * FPS];
            float[] hr = new float[24 * FPS], pr = new float[14 * FPS];
            double wt; bool allPass = true; int q25 = (int)(2.5 * FPS);

            // Test 1
            {
                double tl = 3.247; var qf = new FeatureStream(25); var pf = new FeatureStream(15);
                int ql = 12 * SR, pl = 4 * SR, ps = ql - (int)Math.Round(tl * SR) - pl;
                float[] qa = new float[ql], pa = new float[pl]; Array.Copy(master, 0, qa, 0, ql);
                float lp = 0, ax = 0, ay = 0;
                for (int i = 0; i < pl; i++) { float x = master[ps + i]; lp = 0.65f * lp + 0.35f * x; float ap = 0.7f * (lp - ay) + ax; ax = lp; ay = ap; pa[i] = 0.45f * ap + 0.015f * (float)(rng.NextDouble() * 2 - 1); }
                qf.PushMono48k(qa, ql, 12.0); pf.PushMono48k(pa, pl, 12.0);
                int L = qf.SnapshotInto(24 * FPS, hb, hr, out wt), P = pf.SnapshotInto(14 * FPS, pb, pr, out wt);
                var m = MatchFeatures(hb, hr, L, pb, P - q25, q25, sc);
                double err = Math.Abs(m.AgeSec - tl) * 1000.0;
                bool ok = m.Valid && err < 10.0 && m.Corr >= 0.35 && m.ZScore >= 3.0 && m.Margin >= 0.06;
                Console.WriteLine(string.Format("[Test 1: Codec Distortion]   Err={0:F1}ms Corr={1:F3} -> {2}", err, m.Corr, ok ? "PASS" : "FAIL"));
                allPass &= ok;
            }
            // Test 2
            {
                double tl = 5.612; var qf = new FeatureStream(25); var pf = new FeatureStream(15);
                int ql = 14 * SR, pl = 4 * SR, ps = ql - (int)Math.Round(tl * SR) - pl;
                float[] qa = new float[ql], pa = new float[pl];
                for (int i = 0; i < ql; i++) { double t = (double)i / SR; double vf = 330 + 180 * Math.Sin(1.7 * t); qa[i] = master[i] + (float)(0.35 * Math.Sin(2 * Math.PI * vf * t) + 0.25 * Math.Sin(4 * Math.PI * vf * t)); }
                Array.Copy(master, ps, pa, 0, pl);
                qf.PushMono48k(qa, ql, 14.0); pf.PushMono48k(pa, pl, 14.0);
                int L = qf.SnapshotInto(24 * FPS, hb, hr, out wt), P = pf.SnapshotInto(14 * FPS, pb, pr, out wt);
                var m = MatchFeatures(hb, hr, L, pb, P - q25, q25, sc);
                double err = Math.Abs(m.AgeSec - tl) * 1000.0;
                bool ok = m.Valid && err < 15.0 && m.Corr >= 0.35 && m.Margin >= 0.015;
                Console.WriteLine(string.Format("[Test 2: Vocal vs Accomp]    Err={0:F1}ms Corr={1:F3} -> {2}", err, m.Corr, ok ? "PASS" : "FAIL"));
                allPass &= ok;
            }
            // Test 3
            {
                double tl = 2.185; var qf = new FeatureStream(25); var pf = new FeatureStream(15);
                int pl = 10 * SR, ql = 4 * SR, qs = pl - (int)Math.Round(tl * SR) - ql;
                float[] pa = new float[pl], qa = new float[ql]; Array.Copy(master, 0, pa, 0, pl); Array.Copy(master, qs, qa, 0, ql);
                qf.PushMono48k(qa, ql, 10.0); pf.PushMono48k(pa, pl, 10.0);
                int P = pf.SnapshotInto(14 * FPS, pb, pr, out wt), Q = qf.SnapshotInto(24 * FPS, hb, hr, out wt);
                var m = MatchFeatures(pb, pr, P, hb, Q - q25, q25, sc);
                double err = Math.Abs(m.AgeSec - tl) * 1000.0;
                bool ok = m.Valid && err < 10.0 && m.Corr >= 0.35;
                Console.WriteLine(string.Format("[Test 3: QQ Behind Phone]    Err={0:F1}ms Corr={1:F3} -> {2}", err, m.Corr, ok ? "PASS" : "FAIL"));
                allPass &= ok;
            }
            // Test 4
            {
                var qf = new FeatureStream(25); var pf = new FeatureStream(15);
                float[] qa = new float[10 * SR], other = new float[4 * SR]; Array.Copy(master, 0, qa, 0, qa.Length);
                for (int i = 0; i < other.Length; i++) { double t = (double)i / SR; double bp = t % 0.37; other[i] = (float)(0.25 * Math.Sin(2 * Math.PI * 220 * t) + 0.3 * Math.Exp(-bp * 22) * Math.Sin(2 * Math.PI * 80 * bp) + 0.1 * (rng.NextDouble() * 2 - 1)); }
                qf.PushMono48k(qa, qa.Length, 10.0); pf.PushMono48k(other, other.Length, 10.0);
                int L = qf.SnapshotInto(24 * FPS, hb, hr, out wt), P = pf.SnapshotInto(14 * FPS, pb, pr, out wt);
                var m = MatchFeatures(hb, hr, L, pb, P - q25, q25, sc);
                bool ok = m.Corr < 0.35;
                Console.WriteLine(string.Format("[Test 4: Unrelated Song]     Corr={0:F3} -> {1}", m.Corr, ok ? "PASS" : "FAIL"));
                allPass &= ok;
            }
            // Test 5
            {
                double tl = 4.380; var qf = new FeatureStream(25); var pf = new FeatureStream(15);
                float[] qa = new float[17 * SR]; Array.Copy(master, 0, qa, 5 * SR, 12 * SR);
                int pm = (int)(2.2 * SR); float[] pa = new float[3 * SR + pm];
                Array.Copy(master, 12 * SR - (int)Math.Round(tl * SR) - pm, pa, 3 * SR, pm);
                qf.PushMono48k(qa, qa.Length, 17.0); pf.PushMono48k(pa, pa.Length, 17.0);
                int L = qf.SnapshotInto(24 * FPS, hb, hr, out wt), P = pf.SnapshotInto(14 * FPS, pb, pr, out wt);
                int M = Math.Min(q25, CountTailActiveFrames(pr, P));
                var m = MatchFeatures(hb, hr, L, pb, P - M, M, sc);
                double err = Math.Abs(m.AgeSec - tl) * 1000.0;
                bool ok = m.Valid && err < 10.0 && m.Corr >= 0.70;
                Console.WriteLine(string.Format("[Test 5: Silence Step Trap]  Err={0:F1}ms Corr={1:F3} -> {2}", err, m.Corr, ok ? "PASS" : "FAIL"));
                allPass &= ok;
            }
            // Test 6
            {
                double tl = 3.815; var qf = new FeatureStream(25); var pf = new FeatureStream(15);
                int ql = 12 * SR, pl = 3 * SR, ps = ql - (int)Math.Round(tl * SR) - pl;
                float[] qa = new float[ql], pa = new float[pl];
                for (int i = 0; i < ql; i++) qa[i] = master[i] * 0.008f;
                for (int i = 0; i < pl; i++) pa[i] = master[ps + i] * 0.006f;
                qf.PushMono48k(qa, ql, 12.0); pf.PushMono48k(pa, pl, 12.0);
                int L = qf.SnapshotInto(24 * FPS, hb, hr, out wt), P = pf.SnapshotInto(14 * FPS, pb, pr, out wt);
                int act = CountTailActiveFrames(pr, P); int M = Math.Min(q25, act);
                var m = MatchFeatures(hb, hr, L, pb, P - M, M, sc);
                double err = Math.Abs(m.AgeSec - tl) * 1000.0;
                bool ok = (act >= q25) && m.Valid && err < 10.0 && m.Corr >= 0.70;
                Console.WriteLine(string.Format("[Test 6: Quiet Ballad Intro] Err={0:F1}ms Corr={1:F3} -> {2}", err, m.Corr, ok ? "PASS" : "FAIL"));
                allPass &= ok;
            }
            Console.WriteLine("Self-Test Result: " + (allPass ? "ALL PASSED" : "SOME FAILED"));
            return allPass;
        }

        // =====================================================================
        // 3. Live Real-Time Instance State & Public Control API
        // =====================================================================
        const int RING_SEC = 25;
        const int RING_FRAMES = RING_SEC * SR;
        const int PH_RING_FRAMES = SR;

        volatile bool running = false;
        volatile bool forceResync = false;
        volatile int manualMode = 0; // 0=Auto, 1=QQDirect, 2=PhoneOn
        volatile uint pinnedScrcpyPid = 0;

        double leadConstantSec = 0.460;
        double songTimeNudgeSec = 0.0;
        readonly object cfgLock = new object();
        readonly object playLock = new object();
        readonly object logLock = new object();

        string logPath;
        string outDevName = "";
        string sinkDevName = "";
        bool routingWarning = false;
        string routingWarningText = "";

        string stateStr = "WAITING";
        string alertMsg = "等待播放（先点 QQ音乐 播放 3~5 秒，再点全民K歌）";
        double lastQqLeadSec = 0, lastCorr = 0, activeDelaySec = 0;

        Stopwatch sw;
        float[] qqRingL, qqRingR, phRingL, phRingR;
        long qqWriteFrames = 0, phWriteFrames = 0;
        long qqSongStartFrame = 0;
        double qqSongStartWallTime = 0;
        double qqLastWallTime = 0, phLastWallTime = 0;
        volatile bool smtcClockActive = false;
        FeatureStream qqFeature, phFeature;

        // Live 60fps high-res spectrum buffer fed directly from TV output audio (72 real FFT bins)
        const int VIS_N = 512;
        const int VIS_BINS = 72;
        readonly float[] visRing = new float[VIS_N];
        int visWritePos = 0;
        readonly double[] visRe = new double[VIS_N], visIm = new double[VIS_N];
        readonly float[] visSmooth = new float[VIS_BINS];
        static readonly double[] VisBinPos = BuildVisBinPos();

        static double[] BuildVisBinPos() {
            double[] pos = new double[VIS_BINS];
            double fMin = 50.0, fMax = 12000.0;
            for (int i = 0; i < VIS_BINS; i++) {
                double f = fMin * Math.Pow(fMax / fMin, i / (double)(VIS_BINS - 1));
                pos[i] = Math.Max(1.0, Math.Min(VIS_N / 2 - 2.0, f * VIS_N / SR));
            }
            return pos;
        }

        public void GetLiveSpectrum(float[] dst) {
            if (dst == null || dst.Length == 0) return;
            int wp = Volatile.Read(ref visWritePos);
            for (int i = 0; i < VIS_N; i++) {
                float s = visRing[(wp + i) & (VIS_N - 1)];
                visRe[i] = s * HannWin[i];
                visIm[i] = 0.0;
            }
            Fft(visRe, visIm, VIS_N, false);
            for (int b = 0; b < VIS_BINS; b++) {
                double p = VisBinPos[b];
                int k0 = (int)p;
                double f = p - k0;
                double m0 = Math.Sqrt(visRe[k0] * visRe[k0] + visIm[k0] * visIm[k0]);
                double m1 = Math.Sqrt(visRe[k0 + 1] * visRe[k0 + 1] + visIm[k0 + 1] * visIm[k0 + 1]);
                double mag = m0 * (1.0 - f) + m1 * f;
                float norm = (float)Math.Max(0.0, Math.Min(1.0, (Math.Log10(1e-4 + mag) + 2.3) / 2.6));
                visSmooth[b] = (norm > visSmooth[b])
                    ? (visSmooth[b] * 0.45f + norm * 0.55f)
                    : (visSmooth[b] * 0.84f + norm * 0.16f);
            }
            int n = dst.Length;
            for (int i = 0; i < n; i++) {
                float idx = (n > 1) ? (i * (VIS_BINS - 1.0f) / (n - 1.0f)) : 0f;
                int lo = (int)idx;
                int hi = Math.Min(VIS_BINS - 1, lo + 1);
                float frac = idx - lo;
                dst[i] = visSmooth[lo] * (1.0f - frac) + visSmooth[hi] * frac;
            }
        }

        int outSource = 0; // 0=Mute, 1=QQSync, 2=PhoneDirect
        bool playActive = false;
        long playReadFrame = 0, phReadFrame = 0;
        bool xfadeActive = false; long xfadeOldReadFrame = 0; int xfadePos = 0, xfadeLen = 1920;
        float gainCurrent = 0f, gainTarget = 0f;

        IAudioEndpointVolume sinkEpVol = null;
        bool origSinkMute = false;
        Thread masterMtaThread;

        public AudioSyncEngine(string baseDir, double initialLeadMs) {
            logPath = Path.Combine(baseDir, "syncbeat.log");
            leadConstantSec = Math.Max(0.0, Math.Min(3.0, initialLeadMs / 1000.0));
        }

        void WriteLog(string msg) {
            lock (logLock) {
                try { File.AppendAllText(logPath, string.Format("[{0:HH:mm:ss.fff}] {1}\r\n", DateTime.Now, msg), Encoding.UTF8); } catch {}
            }
        }

        public void SetScrcpyPid(uint pid) { pinnedScrcpyPid = pid; }

        public void SetLeadMs(double ms) {
            double clamped = Math.Max(0.0, Math.Min(3000.0, ms));
            double newC = clamped / 1000.0;
            lock (cfgLock) { leadConstantSec = newC; }
            if (stateStr == "LOCKED") {
                double d = lastQqLeadSec - newC;
                if (d >= 0.02) {
                    ApplyRenderDelay(d, false);
                    alertMsg = string.Format("伴奏提前量 C = {0:F0} ms（已实时生效）", clamped);
                } else {
                    alertMsg = string.Format("C={0:F0}ms 超出当前QQ领先余量({1:F0}ms)", clamped, lastQqLeadSec * 1000.0);
                }
            }
        }

        public double GetLeadMs() { lock (cfgLock) { return leadConstantSec * 1000.0; } }

        public void TogglePhoneMonitor() {
            manualMode = (manualMode == 2) ? 0 : 2;
            if (manualMode == 0) { lock (playLock) { outSource = 0; gainTarget = 0f; } }
            WriteLog("ManualMode -> " + manualMode);
        }

        public void ToggleQqDirect() {
            manualMode = (manualMode == 1) ? 0 : 1;
            if (manualMode == 0) { lock (playLock) { outSource = 0; gainTarget = 0f; } }
            WriteLog("ManualMode -> " + manualMode);
        }

        public void ForceResync() { forceResync = true; }

        public double NudgeSongTime(double deltaSec) {
            lock (cfgLock) {
                songTimeNudgeSec = Math.Max(-30.0, Math.Min(30.0, songTimeNudgeSec + deltaSec));
                return songTimeNudgeSec;
            }
        }

        public void SetSongTimeNudge(double sec) {
            lock (cfgLock) {
                songTimeNudgeSec = Math.Max(-30.0, Math.Min(30.0, sec));
            }
        }

        public double GetSongTimeNudge() {
            lock (cfgLock) { return songTimeNudgeSec; }
        }

        public void SyncToExternalTime(double mediaPosSec, bool isPlaying) {
            if (mediaPosSec < 0.0 || double.IsNaN(mediaPosSec) || double.IsInfinity(mediaPosSec)) return;
            smtcClockActive = true;
            lock (playLock) {
                long wf = Interlocked.Read(ref qqWriteFrames);
                long expectedStart = wf - (long)Math.Round(mediaPosSec * SR);
                double diffSec = Math.Abs((expectedStart - qqSongStartFrame) / (double)SR);
                // Keep sample-accurate 48kHz clock during smooth playback; snap immediately on seek/pause/mid-song start
                if (!isPlaying || diffSec > 0.35) {
                    qqSongStartFrame = expectedStart;
                    if (sw != null) qqSongStartWallTime = sw.Elapsed.TotalSeconds;
                }
            }
        }

        public void ResetSongClock() {
            lock (playLock) {
                qqSongStartFrame = (outSource == 1 && playActive) ? playReadFrame : Interlocked.Read(ref qqWriteFrames);
                if (sw != null) qqSongStartWallTime = sw.Elapsed.TotalSeconds;
            }
            lock (cfgLock) { songTimeNudgeSec = 0.0; }
        }

        // Called immediately when QQMusic's song title changes so back-to-back song switches always reset 0:00 accurately!
        public void NotifySongChanged(double savedOffsetSec = 0.0) {
            if (sw == null) return;
            double now = sw.Elapsed.TotalSeconds;
            lock (playLock) {
                if (now - qqSongStartWallTime > 1.5) {
                    qqSongStartFrame = Interlocked.Read(ref qqWriteFrames) - (long)(0.15 * SR);
                    qqSongStartWallTime = now;
                }
            }
            lock (cfgLock) { songTimeNudgeSec = Math.Max(-30.0, Math.Min(30.0, savedOffsetSec)); }
        }

        public EngineSnapshot GetSnapshot() {
            double cMs, nudge;
            lock (cfgLock) { cMs = leadConstantSec * 1000.0; nudge = songTimeNudgeSec; }
            double songSec = 0.0;
            bool playing = false;
            lock (playLock) {
                long wf = Interlocked.Read(ref qqWriteFrames);
                if ((outSource == 1 || manualMode == 1) && playActive && gainCurrent > 0.05f) {
                    songSec = Math.Max(0.0, (playReadFrame - qqSongStartFrame) / (double)SR + nudge);
                    playing = true;
                } else if (qqSongStartWallTime > 0.0 || smtcClockActive) {
                    // Hold exact offset from QQ Music's paused position (never snap back to 00:00 on pause!)
                    long holdFrame = (activeDelaySec > 0.01) ? (wf - (long)Math.Round(activeDelaySec * SR)) : wf;
                    songSec = Math.Max(0.0, (holdFrame - qqSongStartFrame) / (double)SR + nudge);
                }
            }
            return new EngineSnapshot {
                State = stateStr,
                Alert = alertMsg,
                OutDevice = outDevName,
                SinkDevice = sinkDevName,
                RoutingWarning = routingWarning,
                RoutingWarningText = routingWarningText,
                PhoneRms = phFeature != null ? phFeature.RecentRms : 0f,
                QqRms = qqFeature != null ? qqFeature.RecentRms : 0f,
                QqLeadSec = lastQqLeadSec,
                LeadMs = cMs,
                ActiveDelaySec = activeDelaySec,
                Corr = lastCorr,
                ManualMode = manualMode,
                SongTimeSec = songSec,
                SongTimeNudgeSec = nudge,
                IsPlayingAudio = playing
            };
        }

        void ApplyRenderDelay(double delaySec, bool instantIfSilent) {
            lock (playLock) {
                long wf = Interlocked.Read(ref qqWriteFrames);
                long delayFrames = Math.Max(960, Math.Min(RING_FRAMES - SR, (long)Math.Round(delaySec * SR)));
                long newRead = Math.Max(0, wf - delayFrames);
                outSource = 1;
                if (!playActive || gainCurrent < 0.01f || instantIfSilent) {
                    playReadFrame = newRead; xfadeActive = false; playActive = true; gainTarget = 1.0f;
                } else if (Math.Abs(newRead - playReadFrame) > 48) {
                    xfadeOldReadFrame = playReadFrame; playReadFrame = newRead; xfadePos = 0; xfadeLen = 1920; xfadeActive = true; gainTarget = 1.0f;
                }
                activeDelaySec = (double)delayFrames / SR;
            }
        }

        static uint FindTargetPid(string procName, List<DeviceInfo> devices, out string resolvedName) {
            resolvedName = procName;
            string[] cands = string.Equals(procName, "auto", StringComparison.OrdinalIgnoreCase)
                ? new string[] { "scrcpy", "PhoneExperienceHost" }
                : new string[] { procName };
            foreach (var c in cands) foreach (var d in devices) if (d.AppPids.ContainsKey(c)) { resolvedName = c; return d.AppPids[c]; }
            foreach (var c in cands) { var ps = Process.GetProcessesByName(c); if (ps != null && ps.Length > 0) { resolvedName = c; return (uint)ps[0].Id; } }
            if (string.Equals(procName, "auto", StringComparison.OrdinalIgnoreCase)) resolvedName = "scrcpy/手机连接";
            return 0;
        }

        public void Start() {
            if (running) return;
            running = true;
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch {}
            timeBeginPeriod(1);
            try { File.WriteAllText(logPath, string.Format("=== SyncBeat Engine Log {0:yyyy-MM-dd HH:mm:ss} ===\r\n", DateTime.Now), Encoding.UTF8); } catch {}

            masterMtaThread = new Thread(RunMtaLoop) { IsBackground = true };
            masterMtaThread.SetApartmentState(ApartmentState.MTA);
            masterMtaThread.Start();
        }

        void RunMtaLoop() {
            try {
                var devs = EnumRenderDevices();
                DeviceInfo outDevInfo = null, sinkDevInfo = null;
                foreach (var d in devs) {
                    if (outDevInfo == null && d.Name.IndexOf("HISENSE", StringComparison.OrdinalIgnoreCase) >= 0) outDevInfo = d;
                    if (sinkDevInfo == null && d.Name.IndexOf("Realtek", StringComparison.OrdinalIgnoreCase) >= 0) sinkDevInfo = d;
                }
                if (outDevInfo == null) foreach (var d in devs) if (d.IsDefault) { outDevInfo = d; break; }
                if (sinkDevInfo == null) foreach (var d in devs) if (outDevInfo == null || d.Id != outDevInfo.Id) { sinkDevInfo = d; break; }
                if (outDevInfo == null) { alertMsg = "错误：未找到可用的音频输出设备！"; return; }

                outDevName = outDevInfo.Name;
                sinkDevName = sinkDevInfo != null ? sinkDevInfo.Name : "(无第二输出设备)";

                string rPh = "scrcpy"; uint phPid = pinnedScrcpyPid > 0 ? pinnedScrcpyPid : FindTargetPid("auto", devs, out rPh);
                string tmpQ; uint qqPid = FindTargetPid("QQMusic", devs, out tmpQ);
                WriteLog(string.Format("Start: Out={0} | Sink={1} | Phone={2}({3}) | QQ={4} | C={5:F0}ms", outDevName, sinkDevName, rPh, phPid, qqPid, GetLeadMs()));

                // Check routing on HISENSE
                string chkPh = phPid > 0 ? rPh : "scrcpy";
                bool phOnSink = sinkDevInfo != null && (sinkDevInfo.ActiveApps.Contains(chkPh) || sinkDevInfo.InactiveApps.Contains(chkPh));
                bool qqOnSink = sinkDevInfo != null && (sinkDevInfo.ActiveApps.Contains("QQMusic") || sinkDevInfo.InactiveApps.Contains("QQMusic"));
                bool phBad = outDevInfo.ActiveApps.Contains(chkPh) || (phPid > 0 && !phOnSink);
                bool qqBad = outDevInfo.ActiveApps.Contains("QQMusic") || (qqPid > 0 && !qqOnSink);
                if (sinkDevInfo != null && (phBad || qqBad)) {
                    routingWarning = true;
                    routingWarningText = "提示：请点「音量合成器」确认 QQ音乐 与 scrcpy / 声拍 SyncBeat 投屏 已切到 " + sinkDevInfo.Name;
                }

                // Mute silent sink hardware endpoint
                var en = (IMMDeviceEnumerator)(new MMDeviceEnumerator());
                Guid emptyGuid = Guid.Empty;
                if (sinkDevInfo != null && sinkDevInfo.Id != outDevInfo.Id) {
                    try {
                        IMMDevice sinkDev;
                        if (en.GetDevice(sinkDevInfo.Id, out sinkDev) == 0 && sinkDev != null) {
                            Guid vg = typeof(IAudioEndpointVolume).GUID; object vo;
                            if (sinkDev.Activate(ref vg, 23, IntPtr.Zero, out vo) == 0 && vo != null) {
                                sinkEpVol = (IAudioEndpointVolume)vo;
                                sinkEpVol.GetMute(out origSinkMute);
                                sinkEpVol.SetMute(true, ref emptyGuid);
                            }
                        }
                    } catch {}
                }

                sw = Stopwatch.StartNew();
                qqRingL = new float[RING_FRAMES]; qqRingR = new float[RING_FRAMES];
                phRingL = new float[PH_RING_FRAMES]; phRingR = new float[PH_RING_FRAMES];
                qqFeature = new FeatureStream(25); phFeature = new FeatureStream(15);

                // Start dual Process Loopback capture threads
                var musicCap = StartCaptureWorker("QQMusic", true);
                var phoneCap = StartCaptureWorker("auto", false);

                // Initialize TV Render Output (15ms event-driven WASAPI + MMCSS Pro Audio)
                IMMDevice renDev; Marshal.ThrowExceptionForHR(en.GetDevice(outDevInfo.Id, out renDev));
                Guid acGuid = typeof(IAudioClient).GUID; object renAcObj;
                Marshal.ThrowExceptionForHR(renDev.Activate(ref acGuid, 23, IntPtr.Zero, out renAcObj));
                var renAc = (IAudioClient)renAcObj;

                IntPtr renFmtPtr; Marshal.ThrowExceptionForHR(renAc.GetMixFormat(out renFmtPtr));
                var renFmt = (WAVEFORMATEX)Marshal.PtrToStructure(renFmtPtr, typeof(WAVEFORMATEX));
                int renSr = (int)renFmt.nSamplesPerSec, renCh = renFmt.nChannels;
                bool useEvt = true;
                if (renAc.Initialize(0, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, 150000, 0, renFmtPtr, IntPtr.Zero) < 0) {
                    if (renAc.Initialize(0, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, 300000, 0, renFmtPtr, IntPtr.Zero) < 0) {
                        useEvt = false; Marshal.ThrowExceptionForHR(renAc.Initialize(0, 0, 300000, 0, renFmtPtr, IntPtr.Zero));
                    }
                }
                Marshal.FreeCoTaskMem(renFmtPtr);
                uint renBufFrames; renAc.GetBufferSize(out renBufFrames);
                AutoResetEvent renEvt = null;
                if (useEvt) { renEvt = new AutoResetEvent(false); Marshal.ThrowExceptionForHR(renAc.SetEventHandle(renEvt.SafeWaitHandle.DangerousGetHandle())); }
                Guid rcGuid = typeof(IAudioRenderClient).GUID; object rcObj; Marshal.ThrowExceptionForHR(renAc.GetService(ref rcGuid, out rcObj));
                var renClient = (IAudioRenderClient)rcObj;
                IntPtr prePtr; if (renClient.GetBuffer(renBufFrames, out prePtr) >= 0) renClient.ReleaseBuffer(renBufFrames, 2);
                Marshal.ThrowExceptionForHR(renAc.Start());

                double srcStep = (double)SR / renSr, readFrac = 0.0;
                var renderThread = new Thread(() => {
                    uint taskIdx = 0;
                    IntPtr mmcss = IntPtr.Zero;
                    try { mmcss = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIdx); } catch {}
                    float[] outBuf = new float[renBufFrames * renCh];
                    try {
                        while (running) {
                            if (useEvt) renEvt.WaitOne(20); else Thread.Sleep(5);
                            uint pad; if (renAc.GetCurrentPadding(out pad) < 0) break;
                            uint toWrite = renBufFrames - pad; if (toWrite == 0) continue;
                            IntPtr pOut; if (renClient.GetBuffer(toWrite, out pOut) < 0) break;
                            if (outBuf.Length < toWrite * renCh) outBuf = new float[toWrite * renCh];
                            double nowR = sw.Elapsed.TotalSeconds;
                            bool qqAlive = (qqLastWallTime > 0 && (nowR - qqLastWallTime) < 0.15);
                            bool phAlive = (phLastWallTime > 0 && (nowR - phLastWallTime) < 0.15);

                            lock (playLock) {
                                long wf = Interlocked.Read(ref qqWriteFrames);
                                long pf = Interlocked.Read(ref phWriteFrames);
                                int src = outSource;
                                if (manualMode == 1) {
                                    src = 1;
                                    if (qqAlive) {
                                        long target = Math.Max(0, wf - 1440);
                                        if (!playActive || Math.Abs(playReadFrame - target) > 4800) { playReadFrame = target; readFrac = 0; playActive = true; }
                                        gainTarget = 1.0f;
                                    } else gainTarget = 0.0f;
                                } else if (manualMode == 2) {
                                    src = 2;
                                    if (phAlive) {
                                        long target = Math.Max(0, pf - 1440);
                                        if (Math.Abs(phReadFrame - target) > 4800 || phReadFrame > pf) { phReadFrame = target; readFrac = 0; }
                                        gainTarget = 1.0f;
                                    } else gainTarget = 0.0f;
                                } else if (src == 1 && !qqAlive) gainTarget = 0.0f;

                                for (uint f = 0; f < toWrite; f++) {
                                    if (gainCurrent < gainTarget) gainCurrent = Math.Min(gainTarget, gainCurrent + 0.0005f);
                                    else if (gainCurrent > gainTarget) gainCurrent = Math.Max(gainTarget, gainCurrent - 0.0005f);
                                    float l = 0f, r = 0f;
                                    if (src == 2 && gainCurrent > 0.0001f && phReadFrame < pf) {
                                        if (pf - phReadFrame >= PH_RING_FRAMES - 480) phReadFrame = pf - 1440;
                                        int idx = (int)(phReadFrame % PH_RING_FRAMES);
                                        l = phRingL[idx]; r = phRingR[idx];
                                        readFrac += srcStep; int adv = (int)readFrac; readFrac -= adv;
                                        phReadFrame += adv;
                                        l *= gainCurrent; r *= gainCurrent;
                                    } else if (src == 1 && playActive && gainCurrent > 0.0001f && playReadFrame < wf) {
                                        if (wf - playReadFrame >= RING_FRAMES - 480) playReadFrame = wf - (RING_FRAMES - 4800);
                                        int idx = (int)(playReadFrame % RING_FRAMES);
                                        l = qqRingL[idx]; r = qqRingR[idx];
                                        if (xfadeActive) {
                                            float alpha = (float)xfadePos / xfadeLen;
                                            if (xfadeOldReadFrame < wf && wf - xfadeOldReadFrame < RING_FRAMES) {
                                                int oi = (int)(xfadeOldReadFrame % RING_FRAMES);
                                                l = (1f - alpha) * qqRingL[oi] + alpha * l; r = (1f - alpha) * qqRingR[oi] + alpha * r;
                                            }
                                            if (++xfadePos >= xfadeLen) xfadeActive = false;
                                        }
                                        readFrac += srcStep; int adv = (int)readFrac; readFrac -= adv;
                                        playReadFrame += adv; if (xfadeActive) xfadeOldReadFrame += adv;
                                        l *= gainCurrent; r *= gainCurrent;
                                    }
                                    int bi = (int)(f * renCh);
                                    if (renCh >= 2) { outBuf[bi] = l; outBuf[bi + 1] = r; for (int c = 2; c < renCh; c++) outBuf[bi + c] = 0f; }
                                    else outBuf[bi] = 0.5f * (l + r);
                                    // Feed live visualizer ring with exact TV output mono sample
                                    int vpos = visWritePos;
                                    visRing[vpos] = 0.5f * (l + r);
                                    Volatile.Write(ref visWritePos, (vpos + 1) & (VIS_N - 1));
                                }
                            }
                            Marshal.Copy(outBuf, 0, pOut, (int)(toWrite * renCh));
                            renClient.ReleaseBuffer(toWrite, 0);
                        }
                    } finally {
                        if (mmcss != IntPtr.Zero) { try { AvRevertMmThreadCharacteristics(mmcss); } catch {} }
                    }
                }) { Priority = ThreadPriority.Highest, IsBackground = true };
                renderThread.Start();

                // Aligner thread
                var alignThread = new Thread(RunAlignerLoop) { Priority = ThreadPriority.Normal, IsBackground = true };
                alignThread.Start();

                while (running) Thread.Sleep(100);

                try { renAc.Stop(); } catch {}
                renderThread.Join(500);
                alignThread.Join(500);
                musicCap.Join(500);
                phoneCap.Join(500);
            } catch (Exception ex) {
                alertMsg = "音频引擎错误: " + ex.Message;
                WriteLog("FATAL: " + ex.ToString());
            } finally {
                RestoreSinkMute();
                timeEndPeriod(1);
            }
        }

        Thread StartCaptureWorker(string procName, bool isMusic) {
            var th = new Thread(() => {
                uint curPid = 0; IAudioClient ac = null; IAudioCaptureClient cap = null;
                float[] stereoTmp = new float[4096], monoTmp = new float[2048];
                bool qqWasSilent = true;
                double qqSilentSince = 0;

                while (running) {
                    try {
                        uint desiredPinned = isMusic ? 0u : pinnedScrcpyPid;
                        if (desiredPinned > 0 && curPid != desiredPinned && ac != null) {
                            // User restarted/switched scrcpy -> reconnect immediately!
                            try { ac.Stop(); } catch {}
                            ac = null; cap = null; curPid = 0;
                        }
                        if (curPid == 0 || ac == null) {
                            uint pid = desiredPinned;
                            if (pid > 0) { try { var p = Process.GetProcessById((int)pid); if (p.HasExited) pid = 0; } catch { pid = 0; } }
                            if (pid == 0) { string rn; pid = FindTargetPid(procName, EnumRenderDevices(), out rn); }
                            if (pid == 0) { Thread.Sleep(500); continue; }
                            ac = CreateProcessLoopback(pid);
                            var fmt = new WAVEFORMATEX { wFormatTag = 3, nChannels = 2, nSamplesPerSec = SR, wBitsPerSample = 32, nBlockAlign = 8, nAvgBytesPerSec = SR * 8, cbSize = 0 };
                            IntPtr fp = Marshal.AllocHGlobal(Marshal.SizeOf(fmt)); Marshal.StructureToPtr(fmt, fp, false);
                            int hr = ac.Initialize(0, AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, 1000000, 0, fp, IntPtr.Zero);
                            Marshal.FreeHGlobal(fp);
                            if (hr < 0) { ac = null; Thread.Sleep(500); continue; }
                            Guid cg = typeof(IAudioCaptureClient).GUID; object co; ac.GetService(ref cg, out co);
                            cap = (IAudioCaptureClient)co; ac.Start(); curPid = pid;
                        }
                        uint pkt = 0;
                        if (cap.GetNextPacketSize(out pkt) < 0) { try { ac.Stop(); } catch {} ac = null; cap = null; curPid = 0; Thread.Sleep(300); continue; }
                        while (pkt > 0 && running) {
                            IntPtr pData; uint nf, fl; ulong pos, qpc;
                            if (cap.GetBuffer(out pData, out nf, out fl, out pos, out qpc) < 0) break;
                            double nowSec = sw.Elapsed.TotalSeconds;
                            if (nf > 0) {
                                int nF = (int)nf;
                                if (monoTmp.Length < nF) monoTmp = new float[nF * 2];
                                if ((fl & 2) != 0) {
                                    Array.Clear(monoTmp, 0, nF);
                                    if (isMusic) {
                                        long wf = Interlocked.Read(ref qqWriteFrames);
                                        for (int i = 0; i < nF; i++) { int idx = (int)((wf + i) % RING_FRAMES); qqRingL[idx] = 0f; qqRingR[idx] = 0f; }
                                        Interlocked.Add(ref qqWriteFrames, nF); qqLastWallTime = nowSec;
                                    } else {
                                        long pf = Interlocked.Read(ref phWriteFrames);
                                        for (int i = 0; i < nF; i++) { int idx = (int)((pf + i) % PH_RING_FRAMES); phRingL[idx] = 0f; phRingR[idx] = 0f; }
                                        Interlocked.Add(ref phWriteFrames, nF); phLastWallTime = nowSec;
                                    }
                                } else {
                                    if (stereoTmp.Length < nF * 2) stereoTmp = new float[nF * 4];
                                    Marshal.Copy(pData, stereoTmp, 0, nF * 2);
                                    if (isMusic) {
                                        long wf = Interlocked.Read(ref qqWriteFrames);
                                        float peak = 0f;
                                        for (int i = 0; i < nF; i++) {
                                            float l = stereoTmp[i * 2], r = stereoTmp[i * 2 + 1];
                                            int idx = (int)((wf + i) % RING_FRAMES);
                                            qqRingL[idx] = l; qqRingR[idx] = r;
                                            float m = 0.5f * (l + r); monoTmp[i] = m;
                                            if (Math.Abs(m) > peak) peak = Math.Abs(m);
                                        }
                                        // Detect fresh song start ONLY when SMTC is unavailable (never reset mid-song pause!)
                                        if (peak >= ACTIVE_RMS_THRES * 0.5f) {
                                            if (!smtcClockActive && qqWasSilent && (nowSec - qqSilentSince) > 2.5) {
                                                lock (playLock) { qqSongStartFrame = wf; qqSongStartWallTime = nowSec; }
                                            }
                                            qqWasSilent = false;
                                        } else if (!qqWasSilent) {
                                            qqWasSilent = true; qqSilentSince = nowSec;
                                        }
                                        Interlocked.Add(ref qqWriteFrames, nF); qqLastWallTime = nowSec;
                                    } else {
                                        long pf = Interlocked.Read(ref phWriteFrames);
                                        for (int i = 0; i < nF; i++) {
                                            float l = stereoTmp[i * 2], r = stereoTmp[i * 2 + 1];
                                            int idx = (int)((pf + i) % PH_RING_FRAMES);
                                            phRingL[idx] = l; phRingR[idx] = r; monoTmp[i] = 0.5f * (l + r);
                                        }
                                        Interlocked.Add(ref phWriteFrames, nF); phLastWallTime = nowSec;
                                    }
                                }
                                if (isMusic) qqFeature.PushMono48k(monoTmp, nF, nowSec);
                                else phFeature.PushMono48k(monoTmp, nF, nowSec);
                            }
                            cap.ReleaseBuffer(nf); cap.GetNextPacketSize(out pkt);
                        }
                        Thread.Sleep(1);
                    } catch { if (ac != null) { try { ac.Stop(); } catch {} } ac = null; cap = null; curPid = 0; Thread.Sleep(400); }
                }
                if (ac != null) { try { ac.Stop(); } catch {} }
            }) { Priority = ThreadPriority.AboveNormal, IsBackground = true };
            th.SetApartmentState(ApartmentState.MTA);
            th.Start();
            return th;
        }

        void RunAlignerLoop() {
            var sc = new MatchScratch();
            float[,] qqB = new float[NUM_BANDS, 24 * FPS], phB = new float[NUM_BANDS, 14 * FPS];
            float[] qqR = new float[24 * FPS], phR = new float[14 * FPS];

            bool locked = false, postLockVerified = false;
            double lockedAtSec = 0, candLead = 0, lastPhAct = -10.0, lastQqAct = -10.0, lastVerifySec = 0, lastLogSec = 0;
            int candHits = 0, lowCorrStreak = 0;

            while (running) {
                Thread.Sleep(locked ? 250 : 45);
                double now = sw.Elapsed.TotalSeconds;

                if (forceResync) {
                    forceResync = false; locked = false; candHits = 0; lowCorrStreak = 0;
                    alertMsg = "正在重新对齐..."; writeLogSafe("Manual resync");
                    lock (playLock) { outSource = 0; gainTarget = 0f; }
                }
                if (manualMode == 1) { stateStr = "QQ_DIRECT"; alertMsg = "直通 QQ音乐（再点「直通QQ」返回自动对齐）"; locked = false; candHits = 0; continue; }
                if (manualMode == 2) { stateStr = "PHONE_ON"; alertMsg = "手机试听已开启（可回放全民K歌录音，唱下一首前请关闭）"; locked = false; candHits = 0; continue; }

                bool phOn = (phFeature.LastWallTime > 0 && (now - phFeature.LastWallTime) < 0.25);
                bool qqOn = (qqFeature.LastWallTime > 0 && (now - qqFeature.LastWallTime) < 0.25);
                if (phOn && phFeature.RecentRms >= ACTIVE_RMS_THRES) lastPhAct = now;
                if (qqOn && qqFeature.RecentRms >= ACTIVE_RMS_THRES) lastQqAct = now;

                bool phSilent = (now - lastPhAct) > (locked ? 4.0 : 3.0);
                bool qqSilent = (now - lastQqAct) > 3.5;
                if (phSilent || qqSilent) {
                    if (locked || stateStr != "WAITING") {
                        writeLogSafe(string.Format("Reset -> WAITING (phSilent={0}, qqSilent={1})", phSilent, qqSilent));
                        locked = false; candHits = 0; lowCorrStreak = 0; stateStr = "WAITING";
                        lock (playLock) { outSource = 0; gainTarget = 0f; }
                    }
                    alertMsg = (!qqSilent && phSilent) ? "QQ音乐已就绪（缓冲中），等待手机全民K歌出声..."
                             : (qqSilent && !phSilent) ? "手机有声（静音中；想试听录音请点底部「手机试听」）"
                             : "等待播放（先点 QQ音乐 播放 3~5 秒，再点手机全民K歌）";
                    continue;
                }
                if (!locked) { lock (playLock) { if (outSource == 2) { outSource = 0; gainTarget = 0f; } } }

                double qqT, phT;
                int qqLen = qqFeature.SnapshotInto(24 * FPS, qqB, qqR, out qqT);
                int phLen = phFeature.SnapshotInto(14 * FPS, phB, phR, out phT);
                if (qqLen <= 0 || phLen <= 0) continue;

                int phTail = CountTailActiveFrames(phR, phLen);
                int qMax = (int)(2.5 * FPS), qMin = (int)(1.6 * FPS);
                int qLen = Math.Min(qMax, phTail);
                if (qLen < qMin) {
                    if (!locked) { stateStr = "LISTENING"; alertMsg = string.Format("正在采集有效前奏 ({0:F1}s / 1.6s)...", qLen / (double)FPS); }
                    continue;
                }

                double curC; lock (cfgLock) { curC = leadConstantSec; }

                if (locked) {
                    int longNeed = (int)(3.8 * FPS), longMax = 4 * FPS;
                    if (!postLockVerified && (now - lockedAtSec) >= 4.0 && phTail >= longNeed && qqLen >= longMax) {
                        postLockVerified = true;
                        int lq = Math.Min(longMax, phTail);
                        double expAge = lastQqLeadSec + (qqT - phT);
                        double curLoc = DirectLocalCorr(qqB, qqLen, phB, phLen - lq, lq, expAge);
                        var ml = MatchFeatures(qqB, qqR, qqLen, phB, phLen - lq, lq, sc);
                        writeLogSafe(string.Format("PostLockVerify: curLoc={0:F3} | longBest={1:F3}(m={2:F3}) | curLead={3:F3}s | longLead={4:F3}s",
                            curLoc, ml.Corr, ml.Margin, lastQqLeadSec, ml.AgeSec - (qqT - phT)));
                        if (ml.Valid && ml.Corr >= 0.50 && ml.Corr > curLoc + 0.15 && ml.Margin >= 0.06) {
                            double trueLead = ml.AgeSec - (qqT - phT);
                            if (Math.Abs(trueLead - lastQqLeadSec) > 0.25 && (trueLead - curC) >= 0.02) {
                                lastQqLeadSec = trueLead; lastCorr = ml.Corr;
                                ApplyRenderDelay(trueLead - curC, false);
                                alertMsg = string.Format("长窗口复核已纠偏！(QQ领先 {0:F2}s)", trueLead);
                            }
                        }
                    }
                    if (now - lastVerifySec < 3.0) continue;
                    lastVerifySec = now;
                    double lCorr = DirectLocalCorr(qqB, qqLen, phB, phLen - qLen, qLen, lastQqLeadSec + (qqT - phT));
                    lastCorr = lCorr;
                    if (lCorr >= 0.25) lowCorrStreak = 0;
                    else if (++lowCorrStreak >= 3) {
                        var m = MatchFeatures(qqB, qqR, qqLen, phB, phLen - qLen, qLen, sc);
                        if (m.Valid && m.Corr >= 0.72 && m.ZScore >= 4.0 && m.Margin >= 0.12) {
                            double newLead = m.AgeSec - (qqT - phT);
                            if (Math.Abs(newLead - lastQqLeadSec) > 3.0 && (newLead - curC) >= 0.02) {
                                lastQqLeadSec = newLead; lastCorr = m.Corr;
                                ApplyRenderDelay(newLead - curC, false);
                                alertMsg = string.Format("检测到大幅跳转，已自动重锁！(QQ领先 {0:F2}s)", newLead);
                            }
                        }
                        lowCorrStreak = 0;
                    }
                    continue;
                }

                stateStr = "SEARCHING";
                var fwd = MatchFeatures(qqB, qqR, qqLen, phB, phLen - qLen, qLen, sc);
                double fwdLead = fwd.AgeSec - (qqT - phT);
                lastCorr = fwd.Corr;

                if (now - lastLogSec >= 1.0) {
                    lastLogSec = now;
                    writeLogSafe(string.Format("Search: q={0} phAct={1} qq={2} | lead={3:F3}s corr={4:F3} z={5:F1} m={6:F3}", qLen, phTail, qqLen, fwdLead, fwd.Corr, fwd.ZScore, fwd.Margin));
                }

                bool strongInstant = (fwd.Valid && fwd.Corr >= 0.65 && fwd.ZScore >= 3.5 && fwd.Margin >= 0.10);
                bool normalMatch = (fwd.Valid && fwd.Corr >= 0.35 && fwd.ZScore >= 2.8 && fwd.Margin >= 0.020);
                if (strongInstant || normalMatch) {
                    if (strongInstant) { candLead = fwdLead; candHits = 2; }
                    else if (candHits > 0 && Math.Abs(fwdLead - candLead) < 0.045) { candHits++; candLead = 0.5 * (candLead + fwdLead); }
                    else { candLead = fwdLead; candHits = 1; }

                    if (candHits >= 2) {
                        lastQqLeadSec = candLead;
                        double neededDelay = candLead - curC;
                        if (neededDelay >= 0.02) {
                            locked = true; lockedAtSec = now; postLockVerified = false; lowCorrStreak = 0; lastVerifySec = now;
                            stateStr = "LOCKED";
                            ApplyRenderDelay(neededDelay, true);
                            alertMsg = string.Format("已精准锁相！(相关性={0:F2})", fwd.Corr);
                            writeLogSafe(string.Format("LOCKED: lead={0:F3}s C={1:F3}s delay={2:F3}s corr={3:F3}", candLead, curC, neededDelay, fwd.Corr));
                        } else {
                            stateStr = "QQ_BEHIND"; lock (playLock) { outSource = 0; gainTarget = 0f; }
                            alertMsg = string.Format("QQ音乐领先不足 ({0:F2}s < {1:F2}s)，请把 QQ音乐 往后拉几秒！", candLead, curC);
                        }
                    } else alertMsg = string.Format("发现候选对齐点 (领先 {0:F2}s, Corr={1:F2})...", fwdLead, fwd.Corr);
                } else {
                    candHits = 0;
                    int qqTail = CountTailActiveFrames(qqR, qqLen);
                    int revQ = Math.Min(qLen, qqTail);
                    if (revQ >= qMin && phLen >= revQ + 10) {
                        var rev = MatchFeatures(phB, phR, phLen, qqB, qqLen - revQ, revQ, sc);
                        if (rev.Valid && rev.Corr >= 0.38 && rev.ZScore >= 2.8 && rev.Margin >= 0.020) {
                            double behind = rev.AgeSec + (qqT - phT);
                            stateStr = "QQ_BEHIND"; lastQqLeadSec = -behind; lastCorr = rev.Corr;
                            alertMsg = string.Format("QQ音乐落后 {0:F2} 秒！请把 QQ音乐 往后拉 {1:F0}~{2:F0} 秒", behind, Math.Ceiling(behind + 2.0), Math.Ceiling(behind + 5.0));
                        } else alertMsg = string.Format("搜索匹配中... (Corr={0:F2})", fwd.Corr);
                    }
                }
            }
        }

        void writeLogSafe(string msg) { WriteLog(msg); }

        void RestoreSinkMute() {
            if (sinkEpVol != null) {
                try { Guid g = Guid.Empty; sinkEpVol.SetMute(origSinkMute, ref g); } catch {}
                sinkEpVol = null;
            }
        }

        public void Dispose() {
            running = false;
            if (masterMtaThread != null && masterMtaThread.IsAlive) masterMtaThread.Join(1000);
            RestoreSinkMute();
        }
    }
}
