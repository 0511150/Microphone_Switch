using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MicrophoneSwitch
{
    sealed class RouteDevice
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public override string ToString() { return Name; }
    }

    sealed class RouteBuffer : IWaveProvider
    {
        readonly object sync = new object();
        readonly BufferedWaveProvider buffer;
        bool muted;
        public RouteBuffer(WaveFormat format)
        { buffer = new BufferedWaveProvider(format) { BufferDuration = TimeSpan.FromMilliseconds(200), DiscardOnBufferOverflow = true, ReadFully = true }; }
        public WaveFormat WaveFormat { get { return buffer.WaveFormat; } }
        public bool Muted
        {
            get { lock (sync) return muted; }
            set { lock (sync) { muted = value; buffer.ClearBuffer(); } }
        }
        public void Add(byte[] bytes, int count)
        { lock (sync) { if (!muted) buffer.AddSamples(bytes, 0, count); } }
        public int Read(byte[] bytes, int offset, int count)
        {
            lock (sync) {
                if (muted) { Array.Clear(bytes, offset, count); return count; }
                return buffer.Read(bytes, offset, count);
            }
        }
    }

    sealed class AudioRouter : IDisposable
    {
        readonly MMDeviceEnumerator enumerator = new MMDeviceEnumerator();
        MMDevice inputDevice, controlledDevice;
        WasapiCapture input;
        WasapiOut controlledOutput;
        RouteBuffer controlledBuffer;
        volatile bool stopping;
        public volatile string Error;
        public bool Running { get { return input != null && !stopping && Error == null; } }
        public bool SourceMuted { get { return inputDevice != null && inputDevice.AudioEndpointVolume.Mute; } }
        public bool Muted { get { return controlledBuffer != null && controlledBuffer.Muted; } set { if (controlledBuffer != null) controlledBuffer.Muted = value; } }
        internal static bool IsVirtual(string name)
        {
            return name.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Voicemeeter", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        public static List<RouteDevice> Devices(DataFlow flow, bool virtualOnly)
        {
            var result = new List<RouteDevice>();
            using (var e = new MMDeviceEnumerator()) {
                foreach (var d in e.EnumerateAudioEndPoints(flow, DeviceState.Active)) {
                    using (d) {
                        bool v = IsVirtual(d.FriendlyName);
                        if ((virtualOnly && v) || (!virtualOnly && !v)) result.Add(new RouteDevice { Id = d.ID, Name = d.FriendlyName });
                    }
                }
            }
            return result;
        }
        public AudioRouter(string source, string controlled, bool muted)
        {
            try {
                if (source == controlled) throw new ArgumentException("真实麦克风和虚拟线路必须使用不同设备");
                inputDevice = enumerator.GetDevice(source); controlledDevice = enumerator.GetDevice(controlled);
                if (inputDevice.DataFlow != DataFlow.Capture || IsVirtual(inputDevice.FriendlyName)) throw new ArgumentException("请选择真实麦克风作为输入");
                if (controlledDevice.DataFlow != DataFlow.Render || !IsVirtual(controlledDevice.FriendlyName)) throw new ArgumentException("普通线路必须使用虚拟音频设备");
                input = new WasapiCapture(inputDevice);
                controlledBuffer = new RouteBuffer(input.WaveFormat) { Muted = muted };
                controlledOutput = new WasapiOut(controlledDevice, AudioClientShareMode.Shared, false, 40);
                controlledOutput.Init(controlledBuffer);
                input.DataAvailable += InputData;
                input.RecordingStopped += delegate(object sender, StoppedEventArgs args) { if (!stopping) Error = args.Exception == null ? "麦克风采集已停止" : args.Exception.Message; };
                controlledOutput.PlaybackStopped += OutputStopped;
                controlledOutput.Play(); input.StartRecording();
            } catch { Dispose(); throw; }
        }
        void OutputStopped(object sender, StoppedEventArgs args)
        { if (!stopping) Error = args.Exception == null ? "虚拟线路已停止" : args.Exception.Message; }
        void InputData(object sender, WaveInEventArgs args)
        {
            if (stopping) return;
            try { controlledBuffer.Add(args.Buffer, args.BytesRecorded); }
            catch (Exception e) { Error = e.Message; }
        }
        public void Dispose()
        {
            stopping = true;
            if (input != null) { input.DataAvailable -= InputData; input.Dispose(); input = null; }
            if (controlledOutput != null) { controlledOutput.Dispose(); controlledOutput = null; }
            if (inputDevice != null) { inputDevice.Dispose(); inputDevice = null; }
            if (controlledDevice != null) { controlledDevice.Dispose(); controlledDevice = null; }
            enumerator.Dispose();
        }
        internal static void TestBuffers()
        {
            var format = new WaveFormat(48000, 16, 1);
            var a = new RouteBuffer(format);
            byte[] signal = { 1, 2, 3, 4 }; byte[] actual = new byte[4];
            a.Add(signal, 4); a.Muted = true;
            a.Read(actual, 0, 4); foreach (byte n in actual) if (n != 0) throw new Exception("Muted route leaked queued audio");
            a.Add(signal, 4); a.Muted = false; a.Read(actual, 0, 4); foreach (byte n in actual) if (n != 0) throw new Exception("Stale audio replayed after unmute");
            a.Add(signal, 4); a.Read(actual, 0, 4); if (!Equal(actual, signal)) throw new Exception("Unmuted route lost signal");
            if (a.Read(actual, 0, 4) != 4) throw new Exception("Underrun did not emit silence");
        }
        static bool Equal(byte[] a, byte[] b) { for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false; return true; }
    }
}
