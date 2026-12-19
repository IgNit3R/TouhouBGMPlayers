using NAudio.Wave;

namespace ThbgmPlayer.Audio;

/// <summary>整轨解码后的只读 PCM。每个播放或波形读取器单独持有一个游标。</summary>
public class SharedPcmSource : IAudioSource
{
    private protected SharedPcmSource((WaveFormat Format, byte[] Data, long Intro, long Total) decoded)
    {
        Format = decoded.Format;
        IntroBytes = decoded.Intro;
        TotalBytes = decoded.Total;
        _pcm = new SharedPcm(decoded.Data);
    }

    // 每个读取者有独立游标。播放和扫描都释放后，PCM 才能归还给下一首。
    private sealed class SharedPcm(byte[] data)
    {
        public readonly byte[] Data = data;
        public int Readers = 1;
    }

    private readonly SharedPcm _pcm;
    private bool _disposed;

    private SharedPcmSource(SharedPcmSource source)
    {
        Format = source.Format;
        IntroBytes = source.IntroBytes;
        TotalBytes = source.TotalBytes;
        _pcm = source._pcm;
    }

    internal SharedPcmSource CreateReader()
    {
        lock (_pcm)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _pcm.Readers++;
            return new SharedPcmSource(this);
        }
    }

    private long _position;

    public WaveFormat Format { get; }
    public long IntroBytes { get; }
    public long TotalBytes { get; }
    public long PositionBytes => _position;

    /// <summary>定位。纯内存操作，自动夹取范围并对齐到帧边界。</summary>
    public void Seek(long offsetFromTrackStart)
    {
        long p = Math.Clamp(offsetFromTrackStart, 0, TotalBytes);
        int ba = Format.BlockAlign;
        // 绝不停在半帧上，否则左右声道会错位（同 PcmFileSource）
        if (ba > 0) p -= p % ba;
        _position = p;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long remain = TotalBytes - _position;
        if (remain <= 0) return 0;

        int n = (int)Math.Min(count, remain);
        if (n > 0) Buffer.BlockCopy(_pcm.Data, (int)_position, buffer, offset, n);
        _position += n;
        return n;
    }

    public void Dispose()
    {
        lock (_pcm)
        {
            if (_disposed) return;
            _disposed = true;
            if (--_pcm.Readers == 0) TfMemory.Return(_pcm.Data);
        }
    }
}
