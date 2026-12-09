using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace StylusHost;

public enum PenKind : byte { Hover = 0, Down = 1, Move = 2, Up = 3, Out = 4, Hello = 5 }

public readonly record struct PenSample(PenKind Kind, float X, float Y, uint Pressure, int TiltX, int TiltY,
    bool Eraser, uint TimestampUs, bool Captured);

/// <summary>
/// The iPad captures the Pencil at 240 Hz but hands samples over in bursts, once per display frame,
/// and Wi-Fi adds jitter on top. This replays samples at the spacing they were captured with:
/// each one is injected at (capture time + clock offset + buffer), where the buffer is just large
/// enough to absorb recent jitter (adaptive, capped). All pen injection happens on one thread.
/// </summary>
public sealed class PenPacer : IDisposable
{
    readonly PenInjector _pen;
    readonly MonitorRect _monitor;
    readonly bool _smooth;
    readonly long _maxBufferUs;

    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly object _lock = new();
    readonly Queue<(PenSample Sample, long DueUs)> _queue = new();
    readonly AutoResetEvent _wake = new(false);
    readonly Thread _thread;
    readonly HighResTimer _timer = new();
    volatile bool _running = true;

    // iPad clock (microseconds, unwrapped to 64 bits)
    bool _haveTs;
    uint _lastRawTs;
    long _lastTs;

    // Clock offset = min over a sliding window of (receive time - capture time): the fastest delivery seen.
    long _windowStartUs;
    long _curWindowMin = long.MaxValue, _prevWindowMin = long.MaxValue;
    long Offset => Math.Min(_curWindowMin, _prevWindowMin);

    // How late samples arrive beyond the fastest delivery; the buffer covers its 95th percentile.
    readonly long[] _lateness = new long[256];
    int _latenessCount, _latenessIdx;
    long _bufferUs;
    long _lastDueUs;
    long _lastRecvUs;

    // Stats
    int _statSamples, _statDatagrams;

    public PenPacer(PenInjector pen, MonitorRect monitor, bool smooth, double maxBufferMs)
    {
        _pen = pen;
        _monitor = monitor;
        _smooth = smooth;
        _maxBufferUs = (long)(maxBufferMs * 1000);
        _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "PenPacer" };
        _thread.Start();
    }

    long NowUs => _clock.ElapsedTicks * 1_000_000 / Stopwatch.Frequency;

    /// <summary>Called by the network thread with the samples of one datagram.</summary>
    public void Add(IReadOnlyList<PenSample> samples)
    {
        long now = NowUs;
        lock (_lock)
        {
            _lastRecvUs = now;
            bool penData = false;

            foreach (var s in samples)
            {
                if (s.Kind == PenKind.Hello) continue;
                penData = true;
                long due = now;

                // Only samples stamped with their hardware capture time (Pencil touches) are paced and
                // feed the estimates; hover and keep-alive samples are stamped "now" and go straight out.
                if (s.Captured)
                {
                    long ts = Unwrap(s.TimestampUs);
                    long o = now - ts;
                    if (now - _windowStartUs > 2_000_000)
                    {
                        // Slide the window so slow clock drift between the devices is followed.
                        // An empty window (pen idle) keeps the previous estimate.
                        if (_curWindowMin != long.MaxValue) _prevWindowMin = _curWindowMin;
                        _curWindowMin = long.MaxValue;
                        _windowStartUs = now;
                    }
                    if (o < _curWindowMin) _curWindowMin = o;

                    long late = o - Offset;
                    _lateness[_latenessIdx] = late;
                    _latenessIdx = (_latenessIdx + 1) % _lateness.Length;
                    if (_latenessCount < _lateness.Length) _latenessCount++;

                    if (_smooth)
                        due = Math.Clamp(ts + Offset + _bufferUs, now, now + _maxBufferUs);
                }
                due = Math.Max(due, _lastDueUs);          // keep order
                _lastDueUs = due;
                _queue.Enqueue((s, due));
                _statSamples++;
            }

            if (penData)
            {
                _statDatagrams++;
                if (_smooth) _bufferUs = Math.Min(Percentile95(), _maxBufferUs);
                _wake.Set();
            }
        }
    }

    long Unwrap(uint raw)
    {
        if (!_haveTs)
        {
            _haveTs = true;
            _lastRawTs = raw;
            _lastTs = raw;
            return _lastTs;
        }
        int delta = unchecked((int)(raw - _lastRawTs));
        if (Math.Abs((long)delta) > 30_000_000)
        {
            // Over 30 s jump: the iPad rebooted or this is a different device. Start estimating afresh.
            _curWindowMin = _prevWindowMin = long.MaxValue;
            _latenessCount = 0;
            _lastDueUs = 0;
        }
        _lastRawTs = raw;
        _lastTs += delta;
        return _lastTs;
    }

    long Percentile95()
    {
        if (_latenessCount == 0) return 0;
        var copy = new long[_latenessCount];
        Array.Copy(_lateness, copy, _latenessCount);
        Array.Sort(copy);
        return Math.Max(0, copy[(int)(copy.Length * 0.95)]);
    }

    void Run()
    {
        while (_running)
        {
            (PenSample Sample, long DueUs)? next = null;
            lock (_lock)
            {
                if (_queue.Count > 0) next = _queue.Peek();
            }

            if (next == null)
            {
                _wake.WaitOne(20);
                Watchdog();
                continue;
            }

            long wait = next.Value.DueUs - NowUs;
            if (wait > 200)
            {
                _timer.Wait(wait);
                continue; // re-check: the head may have changed only by being consumed here, but stay simple
            }

            lock (_lock) _queue.Dequeue();
            Inject(next.Value.Sample);
        }
    }

    /// <summary>Testing aid: pace samples and report timing, but inject nothing.</summary>
    public bool DryRun { get; init; }

    long _lastInjectUs;
    readonly List<long> _gaps = new();

    void Inject(PenSample s)
    {
        if (DryRun)
        {
            long now = NowUs;
            if (s.Kind == PenKind.Move && _lastInjectUs > 0)
                lock (_gaps) _gaps.Add(now - _lastInjectUs);
            _lastInjectUs = now;
            return;
        }
        var (x, y) = MonitorMapper.Map(_monitor, s.X, s.Y);
        switch (s.Kind)
        {
            case PenKind.Hover: _pen.Hover(x, y, s.TiltX, s.TiltY, s.Eraser); break;
            case PenKind.Down:
            case PenKind.Move: _pen.Contact(x, y, s.Pressure, s.TiltX, s.TiltY, s.Eraser, false); break;
            case PenKind.Up: _pen.Lift(s.Eraser); break;
            case PenKind.Out: _pen.Leave(s.Eraser); break;
        }
    }

    /// <summary>Never leave the pen stuck down if the "up" packets got lost or Wi-Fi dropped.</summary>
    void Watchdog()
    {
        long idle;
        lock (_lock) idle = NowUs - _lastRecvUs;
        if (_pen.InContact && idle > 250_000) _pen.Lift(false);
        if (_pen.InRange && idle > 1_000_000) _pen.Leave(false);
    }

    /// <summary>Samples and datagrams since the last call, plus current jitter and buffer.</summary>
    public (int Samples, int Datagrams, double JitterMs, double BufferMs) TakeStats()
    {
        lock (_lock)
        {
            var r = (_statSamples, _statDatagrams, Percentile95() / 1000.0, _bufferUs / 1000.0);
            _statSamples = _statDatagrams = 0;
            return r;
        }
    }

    /// <summary>Dry run only: gaps between injected move samples since the last call (median, p95, max in ms).</summary>
    public string TakeGapStats()
    {
        lock (_gaps)
        {
            if (_gaps.Count == 0) return "";
            _gaps.Sort();
            string r = $"| inject gap median {_gaps[_gaps.Count / 2] / 1000.0:0.0} p95 {_gaps[(int)(_gaps.Count * 0.95)] / 1000.0:0.0} max {_gaps[^1] / 1000.0:0.0} ms";
            _gaps.Clear();
            return r;
        }
    }

    public void Dispose()
    {
        _running = false;
        _wake.Set();
        _thread.Join(500);
        _timer.Dispose();
        _wake.Dispose();
    }

    /// <summary>Sub-millisecond sleep via a high-resolution waitable timer (Windows 10 1803+).</summary>
    sealed class HighResTimer : IDisposable
    {
        const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2;
        const uint TIMER_ALL_ACCESS = 0x1F0003;
        readonly SafeWaitHandle _handle;

        public HighResTimer()
        {
            _handle = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (_handle.IsInvalid) // older Windows: normal timer, ~1 ms resolution
                _handle = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TIMER_ALL_ACCESS);
        }

        public void Wait(long microseconds)
        {
            long dueTime = -microseconds * 10; // negative = relative, in 100 ns units
            if (SetWaitableTimer(_handle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
                WaitForSingleObject(_handle, 100);
            else
                Thread.Sleep(1);
        }

        public void Dispose() => _handle.Dispose();

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);

        [DllImport("kernel32.dll")]
        static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
    }
}
