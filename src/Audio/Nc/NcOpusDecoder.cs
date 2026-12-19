using System.IO;
using System.Runtime.InteropServices;
using Concentus;
using ThbgmPlayer.Core;

namespace ThbgmPlayer.Audio;

/// <summary>每条音轨独立持有解码状态。只有 DLL 和入口地址在播放、预读、导出间共享。</summary>
internal sealed class NcOpusDecoder : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public static bool SupportsNative => OperatingSystem.IsWindows() &&
        RuntimeInformation.ProcessArchitecture == Architecture.X64;

    private static readonly Lazy<NativeApi?> Library = new(NativeApi.TryLoad);
    public static string? LoadedVersion => Library.IsValueCreated ? Library.Value?.Version : null;
    private readonly IOpusDecoder? _managed;
    private readonly NativeApi? _api;
    private nint _state;
    public string Name { get; }

    public NcOpusDecoder(OpusDecoderMode mode)
    {
        // 便携目录可能从 x64 复制到 ARM64，旧设置不能让新典无法播放。
        if (SupportsNative && mode != OpusDecoderMode.Managed)
        {
            _api = Library.Value;
            if (_api != null)
            {
                _state = _api.Create(SampleRate, Channels, out int error);
                if (_state != 0)
                {
                    Name = _api.Version;
                    return;
                }
                if (mode == OpusDecoderMode.Native)
                    throw new InvalidOperationException($"libopus 初始化失败（{error}）。请在播放参数中选择「自动」或「Concentus」。");
            }
            else if (mode == OpusDecoderMode.Native)
                throw new InvalidOperationException("无法加载 x64 libopus.dll。请在播放参数中选择「自动」或「Concentus」。");
        }

        // 工厂会自行探测原生库。显式创建托管实现，避免改变并发任务共享的工厂开关。
#pragma warning disable CS0618
        _managed = new Concentus.Structs.OpusDecoder(SampleRate, Channels);
#pragma warning restore CS0618
        Name = $"Concentus {typeof(IOpusDecoder).Assembly.GetName().Version?.ToString(3)}";
    }

    public int Decode(ReadOnlySpan<byte> packet, Span<short> pcm)
    {
        int frames = pcm.Length / Channels;
        if (_managed != null) return _managed.Decode(packet, pcm, frames, false);
        ObjectDisposedException.ThrowIf(_state == 0, this);
        // 固定长度由调用方校验。P/Invoke 仅在调用期间固定两个 span 的起点。
        return _api!.Decode(_state, in MemoryMarshal.GetReference(packet), packet.Length,
            ref MemoryMarshal.GetReference(pcm), frames, 0);
    }

    public void Dispose()
    {
        _managed?.Dispose();
        if (_state != 0) _api!.Destroy(_state);
        _state = 0;
    }

    private sealed class NativeApi
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate nint CreateFn(int rate, int channels, out int error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int DecodeFn(nint state, in byte data, int length, ref short pcm, int frames, int fec);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void DestroyFn(nint state);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint VersionFn();

        public readonly CreateFn Create;
        public readonly DecodeFn Decode;
        public readonly DestroyFn Destroy;
        public readonly string Version;

        private NativeApi(nint handle)
        {
            T Bind<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(handle, name));
            Create = Bind<CreateFn>("opus_decoder_create");
            Decode = Bind<DecodeFn>("opus_decode");
            Destroy = Bind<DestroyFn>("opus_decoder_destroy");
            Version = Marshal.PtrToStringUTF8(Bind<VersionFn>("opus_get_version_string")()) ?? "libopus";
        }

        public static NativeApi? TryLoad()
        {
            // 仅从发布目录按绝对路径加载。绑定成功后 DLL 与进程同寿命。
            string path = Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", "libopus.dll");
            if (!NativeLibrary.TryLoad(path, out var handle)) return null;
            try { return new NativeApi(handle); }
            catch (EntryPointNotFoundException)
            {
                NativeLibrary.Free(handle);
                return null;
            }
        }
    }
}
