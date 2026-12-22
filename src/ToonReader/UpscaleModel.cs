using System.IO;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ToonReader;

/// <summary>随阅读器分发的本地超分模型。参数与原 Fushi/waifu2x swin_unet_art 2× 参考一致。</summary>
public static class UpscaleModelInfo
{
    public const string Id = "swin_unet_art_scale2x";
    public const string DisplayName = "waifu2x swin_unet_art 2×（保真）";
    public const int Scale = 2;
    public const int Channels = 3;
    public const int Tile = 384;
    public const int Pad = 72;
    public const int InputSize = 576;
    public const int Offset = 16;
    public const int OutputSize = 1120;
    public const int JpegQuality = 94;
    public const int CacheSchema = 1;
    public const string ModelSha256 = "490be4998c29052663e3859e6cfdb3d3f80f4a244f88e9c759e22c8d23faa30a";
    public const string ResourceName = "ToonReader.UpscaleModels.swin_unet_art_scale2x.onnx";

    /// <summary>读取嵌入程序集的模型并核对 SHA-256；缺失或被改动时任务失败回退原图，不联网补齐。</summary>
    public static byte[] LoadVerifiedModel()
    {
        using var stream = typeof(UpscaleModelInfo).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("阅读器缺少内置超分模型");
        using var ms = new MemoryStream(checked((int)stream.Length));
        stream.CopyTo(ms);
        var bytes = ms.ToArray();
        string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(hash, ModelSha256, StringComparison.Ordinal))
            throw new InvalidDataException("内置超分模型校验值不符，拒绝加载");
        return bytes;
    }
}

/// <summary>源页解码后的 RGB24（3 通道）或 Gray8（1 通道）像素，行优先、无行间填充。</summary>
public sealed class SourcePixels
{
    public int Width { get; }
    public int Height { get; }
    public int Channels { get; }
    public byte[] Data { get; }
    public bool IsGray => Channels == 1;

    public SourcePixels(int width, int height, int channels, byte[] data)
    {
        if (width <= 0 || height <= 0 || channels is not (1 or 3)) throw new ArgumentException("非法源像素格式");
        if (data.LongLength != (long)width * height * channels) throw new ArgumentException("源像素长度不匹配");
        Width = width; Height = height; Channels = channels; Data = data;
    }
}

public sealed record UpscalePixelsResult(int Width, int Height, bool IsGray, byte[] Pixels);

/// <summary>WIC 解码与 JPEG 缓存编码。只在后台任务线程调用；源流只读，缓存先写临时文件后原子替换。</summary>
public static class UpscaleImageCodec
{
    public static SourcePixels Decode(Stream stream)
    {
        if (stream.CanSeek) stream.Position = 0;
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0) throw new InvalidDataException("图像没有可解码的帧");
        var frame = decoder.Frames[0];
        bool gray = frame.Format == PixelFormats.Gray8;
        var target = gray ? PixelFormats.Gray8 : PixelFormats.Rgb24;
        BitmapSource pixels = frame.Format == target ? frame : new FormatConvertedBitmap(frame, target, null, 0);
        if (pixels.CanFreeze) pixels.Freeze();
        int w = pixels.PixelWidth, h = pixels.PixelHeight;
        int channels = gray ? 1 : 3;
        int stride = checked(w * channels);
        var data = new byte[checked(stride * h)];
        pixels.CopyPixels(data, stride, 0);
        return new SourcePixels(w, h, channels, data);
    }

    /// <summary>把模型 2× 像素编码成 JPEG q94。Grayscale → Gray8，彩色 → RGB24（不丢通道/不会误转彩色）。</summary>
    public static byte[] EncodeJpeg(byte[] pixels, int width, int height, bool gray)
    {
        int stride = checked(width * (gray ? 1 : 3));
        if (pixels.LongLength != (long)stride * height) throw new ArgumentException("输出像素长度不匹配");
        var source = BitmapSource.Create(width, height, 96, 96, gray ? PixelFormats.Gray8 : PixelFormats.Rgb24,
            null, pixels, stride);
        source.Freeze();
        var encoder = new JpegBitmapEncoder { QualityLevel = UpscaleModelInfo.JpegQuality };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream(checked(pixels.Length / 2));
        encoder.Save(ms);
        return ms.ToArray();
    }
}

/// <summary>一次 ONNX Runtime 会话。使用固定 576² 输入与反射上下文分块，只写回有效 384²×2 区域。</summary>
/// <summary>真实 DirectML/CPU 后端或测试替身；用于验证初始化/运行期故障自动回退。</summary>
internal interface IUpscaleBackend : IDisposable
{
    UpscalePixelsResult Upscale(SourcePixels src, Action<int, int>? tileProgress, CancellationToken token);
}

public sealed class UpscaleInference : IDisposable, IUpscaleBackend
{
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly DenseTensor<float> _input;
    private readonly int _plane = UpscaleModelInfo.InputSize * UpscaleModelInfo.InputSize;
    private bool _disposed;

    public bool IsDirectML { get; }
    public double WarmupSeconds { get; private set; }

    public UpscaleInference(byte[] model, bool useDirectML)
    {
        if (model is null || model.Length < 1024) throw new ArgumentException("模型内容为空");
        using var so = new SessionOptions
        {
            EnableMemoryPattern = false,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
        };
        if (useDirectML)
        {
            // CPU 作为构图/不支持节点的后端；主要可执行节点由 DirectML 设备执行。
            so.AppendExecutionProvider_DML(0);
        }
        else
        {
            so.IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount, 4, 8);
            so.InterOpNumThreads = 1;
        }
        _session = new InferenceSession(model, so);
        if (_session.InputMetadata.Count != 1) throw new InvalidDataException("超分模型输入数量不符合预期");
        _inputName = _session.InputMetadata.Keys.First();
        _input = new DenseTensor<float>(new float[3 * _plane], new[] { 1, 3, UpscaleModelInfo.InputSize, UpscaleModelInfo.InputSize });
        IsDirectML = useDirectML;
        Warmup();
    }

    private void Warmup()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // 与原实验一致的横向 ramp：初始化首次 DirectML 编译路径并排除全零输出。
        var b = _input.Buffer.Span;
        int n = UpscaleModelInfo.InputSize;
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float v = 0.12f + (0.88f - 0.12f) * x / (n - 1);
                int p = y * n + x;
                b[p] = v; b[_plane + p] = v; b[2 * _plane + p] = v;
            }
        using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, _input) });
        var output = results[0].AsTensor<float>();
        if (output.Dimensions.Length != 4 || output.Dimensions[0] != 1 || output.Dimensions[1] != 3 ||
            output.Dimensions[2] != UpscaleModelInfo.OutputSize || output.Dimensions[3] != UpscaleModelInfo.OutputSize)
            throw new InvalidDataException("超分模型输出形状不符合 1×3×1120×1120");
        double sum = 0, sum2 = 0; long count = 0;
        foreach (float v in output.ToArray())
        {
            if (!float.IsFinite(v)) throw new InvalidDataException("超分模型输出含 NaN/Infinity");
            sum += v; sum2 += v * v; count++;
        }
        if (count == 0 || sum2 / count - Math.Pow(sum / count, 2) < 1e-5)
            throw new InvalidDataException("超分模型热身输出缺乏响应");
        WarmupSeconds = sw.Elapsed.TotalSeconds;
    }

    private static int[] ReflectIndices(int start, int count, int n)
    {
        var a = new int[count];
        if (n == 1) return a;
        long period = 2L * (n - 1);
        for (int j = 0; j < count; j++)
        {
            long m = (start + (long)j) % period;
            if (m < 0) m += period;
            a[j] = (int)(m >= n ? period - m : m);
        }
        return a;
    }

    private void FillInput(SourcePixels src, int tx, int ty)
    {
        const int tile = UpscaleModelInfo.Tile, pad = UpscaleModelInfo.Pad, n = UpscaleModelInfo.InputSize;
        int x0 = tx * tile - pad, y0 = ty * tile - pad;
        int[] xs = ReflectIndices(x0, n, src.Width), ys = ReflectIndices(y0, n, src.Height);
        var dst = _input.Buffer.Span;
        var data = src.Data;
        for (int y = 0; y < n; y++)
        {
            int srcRow = ys[y] * src.Width * src.Channels;
            int dstRow = y * n;
            if (src.Channels == 1)
            {
                for (int x = 0; x < n; x++)
                {
                    float v = data[srcRow + xs[x]] * (1f / 255f);
                    int p = dstRow + x;
                    dst[p] = v; dst[_plane + p] = v; dst[2 * _plane + p] = v;
                }
            }
            else
            {
                for (int x = 0; x < n; x++)
                {
                    int p = srcRow + xs[x] * 3, q = dstRow + x;
                    dst[q] = data[p] * (1f / 255f);
                    dst[_plane + q] = data[p + 1] * (1f / 255f);
                    dst[2 * _plane + q] = data[p + 2] * (1f / 255f);
                }
            }
        }
    }

    private static byte ToByte(float v)
    {
        float q = v * 255f + 0.5f;
        if (!(q > 0f)) return 0;
        if (q >= 255f) return 255;
        return (byte)(int)q;
    }

    /// <summary>整页推理。tileProgress(完成块数, 总块数) 在每个块的 Run 完成后调用；取消只在块间生效。</summary>
    public UpscalePixelsResult Upscale(SourcePixels src, Action<int, int>? tileProgress, CancellationToken token)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(UpscaleInference));
        int tw = checked(src.Width * UpscaleModelInfo.Scale), th = checked(src.Height * UpscaleModelInfo.Scale);
        int channels = src.IsGray ? 1 : 3;
        var output = new byte[checked(tw * th * channels)];
        int tilesX = (src.Width + UpscaleModelInfo.Tile - 1) / UpscaleModelInfo.Tile;
        int tilesY = (src.Height + UpscaleModelInfo.Tile - 1) / UpscaleModelInfo.Tile;
        int total = checked(tilesX * tilesY), done = 0;
        // 输入外扩 Pad，再截去模型在两侧不稳定的 Offset；参考实现的有效区从 2*Pad-Offset 开始。
        const int validStart = UpscaleModelInfo.Pad * UpscaleModelInfo.Scale - UpscaleModelInfo.Offset;
        for (int ty = 0; ty < tilesY; ty++)
        {
            for (int tx = 0; tx < tilesX; tx++)
            {
                token.ThrowIfCancellationRequested();
                FillInput(src, tx, ty);
                using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, _input) });
                var ot = results[0].AsTensor<float>();
                if (ot is not DenseTensor<float>) throw new InvalidDataException("模型输出不是连续张量");
                int sx0 = tx * UpscaleModelInfo.Tile, sy0 = ty * UpscaleModelInfo.Tile;
                int validW = Math.Min(UpscaleModelInfo.Tile, src.Width - sx0) * UpscaleModelInfo.Scale;
                int validH = Math.Min(UpscaleModelInfo.Tile, src.Height - sy0) * UpscaleModelInfo.Scale;
                for (int row = 0; row < validH; row++)
                {
                    int dstP = ((sy0 * UpscaleModelInfo.Scale + row) * tw + sx0 * UpscaleModelInfo.Scale) * channels;
                    if (src.IsGray)
                    {
                        for (int col = 0; col < validW; col++)
                        {
                            int oy = validStart + row, ox = validStart + col;
                            float avg = (ot[0, 0, oy, ox] + ot[0, 1, oy, ox] + ot[0, 2, oy, ox]) / 3f;
                            output[dstP + col] = ToByte(avg);
                        }
                    }
                    else
                    {
                        for (int col = 0; col < validW; col++)
                        {
                            int oy = validStart + row, ox = validStart + col, q = dstP + col * 3;
                            output[q] = ToByte(ot[0, 0, oy, ox]);
                            output[q + 1] = ToByte(ot[0, 1, oy, ox]);
                            output[q + 2] = ToByte(ot[0, 2, oy, ox]);
                        }
                    }
                }
                done++;
                tileProgress?.Invoke(done, total);
            }
        }
        return new UpscalePixelsResult(tw, th, src.IsGray, output);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Dispose();
    }
}

/// <summary>优先 DirectML；初始化或单页推理失败时在当前任务内改为 CPU 重试整页，原图/已完成缓存不受影响。</summary>
public sealed class AdaptiveUpscaler : IDisposable
{
    private readonly byte[] _model;
    private IUpscaleBackend? _current;
    private bool _dml = true;
    public string ProviderName => _current is null ? "准备中" : (_dml ? "DirectML" : "CPU");
    public bool FallbackOccurred { get; private set; }
    public string FallbackMessage { get; private set; } = "";
    public Action<string>? FallbackNotice { get; set; }
    internal Func<bool, IUpscaleBackend>? BackendFactory { get; set; }

    public AdaptiveUpscaler(byte[] model, bool preferDirectML = true)
    {
        _model = model;
        _dml = preferDirectML;
    }

    private void NotifyFallback(Exception ex)
    {
        FallbackOccurred = true;
        _dml = false;
        FallbackMessage = $"DirectML 不可用，已自动改用 CPU：{ex.Message}";
        Log.W("AI超分 " + FallbackMessage);
        try { FallbackNotice?.Invoke(FallbackMessage); } catch { }
    }

    /// <summary>在当前任务线程加载并热身模型，使设备信息/回退可在处理第一页前显示。</summary>
    public void Prepare(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Ensure();
    }

    private void Ensure()
    {
        if (_current is not null) return;
        IUpscaleBackend Create(bool direct) => BackendFactory is not null ? BackendFactory(direct) : new UpscaleInference(_model, direct);
        if (_dml)
        {
            try
            {
                _current = Create(true);
                return;
            }
            catch (Exception ex)
            {
                NotifyFallback(ex);
                _dml = false;
            }
        }
        _current = Create(false);
    }

    public UpscalePixelsResult Upscale(SourcePixels src, Action<int, int>? tileProgress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Ensure();
        if (!_dml) return _current!.Upscale(src, tileProgress, token);
        try
        {
            return _current!.Upscale(src, tileProgress, token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            NotifyFallback(ex);
            try { _current?.Dispose(); } catch { }
            _current = null; _dml = false;
            _current = BackendFactory is not null ? BackendFactory(false) : new UpscaleInference(_model, useDirectML: false);
            return _current.Upscale(src, tileProgress, token);
        }
    }

    public void Dispose()
    {
        try { _current?.Dispose(); } catch { }
        _current = null;
    }
}
