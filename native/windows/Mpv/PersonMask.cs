using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.AI.MachineLearning;

namespace Viora.WinUI.Mpv;

/// <summary>One local Windows ML session per active player. Never queue video behind inference.</summary>
internal sealed class PersonMask(Func<long>? clock = null) : IDisposable
{
    private const int Idle = 0, Busy = 1, Stopped = 2;
    private const int Side = 192, Pixels = Side * Side;
    private readonly byte[] _bgra = new byte[Pixels * 4];
    private int _state, _generation;
    private volatile string? _failure;
    private PersonMaskGrid? _frame;
    private Segmenter? _segmenter;

    internal bool CanAccept => Volatile.Read(ref _state) == Idle;
    internal PersonMaskGrid? Current => Volatile.Read(ref _frame) is { } frame &&
        frame.Fresh(Volatile.Read(ref _generation), Environment.TickCount64, clock?.Invoke() ?? 0) ? frame : null;

    internal string Status => _failure ?? (Current switch
    {
        { Occupied: true } frame => $"正在避让人物 · {Environment.TickCount64 - frame.CapturedMs} ms",
        { } => "未检测到人物",
        _ => "等待新画面 · 优先使用边缘",
    });

    // The D3D11 sampler stretches the entire presented image, including bars.
    // The render thread can reuse its buffer immediately after this copy.
    internal void Submit(byte[] bgra, int width, int height, long captured, long positionMs)
    {
        if (width != Side || height != Side || bgra.Length != _bgra.Length) return;
        int generation = Volatile.Read(ref _generation);
        if (Interlocked.CompareExchange(ref _state, Busy, Idle) != Idle) return;
        if (Volatile.Read(ref _frame) != null && PersonMaskGrid.Cut(_bgra, bgra))
            Volatile.Write(ref _frame, null);
        bgra.CopyTo(_bgra, 0);
        _ = Task.Run(() => Analyze(generation, captured, positionMs));
    }

    internal void Clear()
    {
        Interlocked.Increment(ref _generation);
        Volatile.Write(ref _frame, null);
    }

    private void Analyze(int generation, long captured, long positionMs)
    {
        try
        {
            if (generation != Volatile.Read(ref _generation)) return;
            _segmenter ??= new Segmenter();
            if (generation != Volatile.Read(ref _generation) || Environment.TickCount64 - captured > 500) return;
            var frame = _segmenter.Evaluate(_bgra, generation, captured, positionMs);
            if (generation == Volatile.Read(ref _generation)) Volatile.Write(ref _frame, frame);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _failure = e is FileNotFoundException ? "缺少人物分割模型" : $"识别不可用（0x{e.HResult:X8}）";
            Dispose();
            Log(_segmenter is null ? "load" : "evaluate", e);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _state, Idle, Busy) == Stopped) Release();
        }
    }

    public void Dispose()
    {
        // The current worker owns the session through Evaluate. Only the
        // transition from idle can give disposal to a separate worker.
        var previous = Interlocked.Exchange(ref _state, Stopped);
        Clear();
        if (previous == Idle && _segmenter != null) _ = Task.Run(Release);
    }

    private void Release()
    {
        try { _segmenter?.Dispose(); }
        catch (Exception e) when (e is not OutOfMemoryException) { Log("release", e); }
        _segmenter = null;
    }

    private static void Log(string stage, Exception e)
    {
        string line = $"operation=danmaku_mask stage={stage} outcome=failed errorCode={e.GetType().Name} hresult=0x{e.HResult:X8}";
#if VIORA_ENGINE
        EngineTrial.AppLog.Write(line);
#else
        Console.Error.WriteLine(line);
#endif
    }

    private sealed class Segmenter : IDisposable
    {
        // Bind the two tensors once. Windows ML accesses these buffers directly.
        private readonly byte[] _rgb = new byte[3 * Pixels * sizeof(float)];
        private readonly byte[] _scores = new byte[2 * Pixels * sizeof(float)];
        private readonly LearningModelSession _session;
        private readonly LearningModelBinding _binding;
        private readonly TensorFloat _input, _output;

        internal Segmenter()
        {
            try
            {
                var file = Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "pphumanseg.onnx");
                if (!File.Exists(file)) throw new FileNotFoundException();
                using var model = LearningModel.LoadFromFilePath(file);
                _session = new LearningModelSession(model, new LearningModelDevice(LearningModelDeviceKind.Cpu), CpuOptions());
                _binding = new LearningModelBinding(_session);
                _input = TensorFloat.CreateFromBuffer([1, 3, Side, Side], _rgb.AsBuffer());
                _output = TensorFloat.CreateFromBuffer([1, 2, Side, Side], _scores.AsBuffer());
                _binding.Bind("x", _input);
                _binding.Bind("save_infer_model/scale_0.tmp_1", _output);
            }
            catch { Dispose(); throw; }
        }

        // The default WinML CPU pool can occupy every logical core. The
        // ILearningModelSessionOptionsNative override in windows.ai.machinelearning.native.h
        // keeps inference on the worker that calls Evaluate, away from playback.
        private static unsafe LearningModelSessionOptions CpuOptions()
        {
            var options = new LearningModelSessionOptions { CloseModelOnSessionCreation = true };
            var unknown = ((WinRT.IWinRTObject)options).NativeObject.ThisPtr;
            var iid = new Guid("c71e953f-37b4-4564-8658-d8396866db0d");
            if (Marshal.QueryInterface(unknown, in iid, out var native) >= 0)
            {
                try
                {
                    var setThreads = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)(*(IntPtr**)native)[3];
                    Marshal.ThrowExceptionForHR(setThreads(native, 1));
                }
                finally { Marshal.Release(native); }
            }
            return options;
        }

        internal PersonMaskGrid Evaluate(byte[] bgra, int generation, long captured, long positionMs)
        {
            var rgb = MemoryMarshal.Cast<byte, float>(_rgb.AsSpan());
            for (int p = 0; p < Pixels; p++)
            {
                rgb[p] = bgra[p * 4 + 2] / 127.5f - 1;
                rgb[p + Pixels] = bgra[p * 4 + 1] / 127.5f - 1;
                rgb[p + Pixels * 2] = bgra[p * 4] / 127.5f - 1;
            }
            _session.Evaluate(_binding, string.Empty);
            var output = MemoryMarshal.Cast<byte, float>(_scores);
            return new PersonMaskGrid(output[Pixels..], generation, captured, positionMs);
        }

        public void Dispose()
        {
            _binding?.Clear();
            _output?.Dispose();
            _input?.Dispose();
            _session?.Dispose();
        }
    }
}
