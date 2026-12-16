using Microsoft.ML.OnnxRuntime;

namespace NovaVMS.App.Services;

/// <summary>Used exclusively by one tile's inference queue, including disposal.</summary>
internal sealed class ZoomNetwork : IDisposable
{
    private const int Opaque = unchecked((int)0xff000000);
    private const int MaximumThreads = 4;
    private const string InputName = "frames";
    private const string OutputName = "image";

    private InferenceSession? _session;
    private bool _directMl = OperatingSystem.IsWindows();

    public void Process(ZoomInput input, int[] pixels)
    {
        try
        {
            Run(input, pixels);
        }
        catch (Exception ex) when (_directMl && ex is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException)
        {
            UnhandledExceptionLogger.Log("DirectML unavailable for zoom, retrying on CPU", ex);
            _directMl = false;
            Dispose();

            Run(input, pixels);
        }
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
    }

    private static int Channel(float value)
    {
        return (int)Math.Clamp(value * 255f + .5f, 0, 255);
    }

    private InferenceSession Open()
    {
        using var options = new SessionOptions
        {
            IntraOpNumThreads = Math.Min(MaximumThreads, Environment.ProcessorCount),
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            EnableMemoryPattern = false
        };

        if (_directMl)
        {
            options.AppendExecutionProvider_DML(0);
        }

        var path = Path.Combine(AppContext.BaseDirectory, "SuperResolution", "FSRCNN.onnx");

        return new InferenceSession(path, options);
    }

    private void Run(ZoomInput input, int[] pixels)
    {
        _session ??= Open();

        using var frames = OrtValue.CreateTensorValueFromMemory(input.Data, input.Shape);
        using var options = new RunOptions();
        using var results = _session.Run(options, [InputName], [frames], [OutputName]);

        var image = results[0].GetTensorDataAsSpan<float>();
        var plane = input.OutputSize.Width * input.OutputSize.Height;

        for (var i = 0; i < plane; i++)
        {
            pixels[i] = Opaque | (Channel(image[i]) << 16) | (Channel(image[plane + i]) << 8) | Channel(image[2 * plane + i]);
        }
    }
}
