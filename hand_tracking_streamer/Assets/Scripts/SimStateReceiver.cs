// SimStateReceiver.cs — the MuJoCo downlink, headset side.
//
// Reads newline-delimited sim_state packets from the PC and hands the main
// thread the *latest* one. The PC listens; this dials out, exactly as the
// hand-pose stream already does, so `adb reverse tcp:8002 tcp:8002` makes the
// PC's publisher reachable at 127.0.0.1 over the USB cable.
//
// Two rules this file exists to enforce, both from the project plan and both
// the kind of thing that is easy to get wrong and hard to see afterwards.
//
// 1. THE NETWORK THREAD NEVER TOUCHES A GameObject. Unity's API is main-thread
//    only; calling it from here does not reliably throw, it corrupts state or
//    crashes minutes later somewhere unrelated. So this class produces bytes
//    and nothing else. SimStateApplier is the only thing that moves anything.
//
// 2. DRAIN TO THE LATEST, ALWAYS. A receiver that queues packets and applies
//    them one per frame looks correct on a desk and accumulates unbounded lag
//    the moment the producer is faster than the display — the failure the plan
//    calls out as the hardest to diagnose, because nothing errors: the robot
//    just drifts further and further behind the operator's hand.
//
//    The structural answer is to make queueing impossible rather than to
//    remember not to do it. This thread keeps ONE line buffer and overwrites
//    it. A packet that arrives while the previous one is still unread is not
//    late, it is *better*, and the old one has no value at all. There is no
//    queue to grow.
//
// Parsing deliberately happens on the main thread, in SimStateApplier, and not
// here — because only the latest packet is ever parsed, so the cost is one
// parse per rendered frame (~72/s) instead of one per packet, whatever rate the
// PC sends at. Doing it here would parse packets that are then thrown away.

using System;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;

public class SimStateReceiver : MonoBehaviour
{
    [Tooltip("The PC, reached through `adb reverse tcp:8002 tcp:8002` over USB.")]
    public string host = "127.0.0.1";

    [Tooltip("Must match sim/vr_link.py's DEFAULT_PORT. Not 8000 (hand pose) or "
           + "8001 (passthrough video): a state write must never sit in front of a "
           + "pose frame.")]
    public int port = 8002;

    [Tooltip("Seconds between reconnect attempts while the PC is not publishing.")]
    public float retrySeconds = 1.0f;

    [Tooltip("A link with nothing on it for this long is reported as stale. The "
           + "robot then holds its last pose rather than being hidden — a hand that "
           + "vanishes mid-grasp is worse than one that stops.")]
    public float staleSeconds = 0.5f;

    // --- what the main thread reads -------------------------------------------
    // Double-buffered: the network thread fills _incoming, then swaps it with
    // _latest under the lock. The main thread swaps _latest out for its own
    // spare. No allocation per packet after the first few, and no copy.
    private readonly object _lock = new object();
    private byte[] _latest;
    private int _latestLength;
    private bool _unread;

    private Thread _thread;
    private volatile bool _running;
    private volatile bool _connected;
    private volatile int _packets;
    private volatile int _reconnects;
    private volatile int _oversized;

    // Arrival is stamped on the network thread, so it CANNOT use UnityEngine.Time
    // — that API is main-thread only, and the first draft of this file called it
    // from ReadLoop. It would not have thrown; it would have returned a stale or
    // garbage value, and "the link looks stale but packets are arriving" is
    // precisely the sort of ghost this file is written to avoid. Stopwatch is
    // thread-safe and monotonic, which is all a staleness test needs.
    private static readonly System.Diagnostics.Stopwatch Clock =
        System.Diagnostics.Stopwatch.StartNew();
    private long _lastArrivalTicks = -1;

    public bool Connected => _connected;
    public int PacketsReceived => _packets;
    public int Reconnects => _reconnects;
    public int OversizedDropped => _oversized;

    /// <summary>Seconds since a packet last arrived, or -1 if none ever has.</summary>
    public double SecondsSincePacket
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastArrivalTicks);
            if (ticks < 0) return -1.0;
            return (Clock.ElapsedTicks - ticks) / (double)System.Diagnostics.Stopwatch.Frequency;
        }
    }

    /// <summary>True when the link is up but has gone quiet.</summary>
    public bool Stale
    {
        get
        {
            double age = SecondsSincePacket;
            return age < 0 || age > staleSeconds;
        }
    }

    /// <summary>
    /// Hand over the newest unread packet, if there is one. Returns false when
    /// nothing new has arrived since the last call — which is the normal case
    /// whenever the display is faster than the link, and means "keep drawing
    /// what you already have".
    /// </summary>
    /// <remarks>
    /// The caller passes its own buffer in and gets the packet's buffer back;
    /// they are swapped rather than copied. Call from the main thread only.
    /// </remarks>
    public bool TryTakeLatest(ref byte[] buffer, out int length)
    {
        lock (_lock)
        {
            if (!_unread)
            {
                length = 0;
                return false;
            }
            byte[] spare = buffer;
            buffer = _latest;
            length = _latestLength;
            _latest = spare;          // the network thread refills this one
            _unread = false;
            return true;
        }
    }

    private void OnEnable()
    {
        _running = true;
        _thread = new Thread(ReadLoop) { IsBackground = true, Name = "SimStateReceiver" };
        _thread.Start();
    }

    private void OnDisable()
    {
        _running = false;
        // Not Join()ed with a long timeout: the socket read blocks, and waiting
        // on it stalls scene teardown. The thread is background, so the process
        // does not wait for it either way.
        _thread?.Join(200);
        _thread = null;
        _connected = false;
    }

    private void ReadLoop()
    {
        // Grown on demand and then reused. 64 KiB holds ~23 bodies at ~90 B
        // each with room to spare; a packet larger than MaxLine is refused
        // rather than allowed to grow the buffer without bound, because an
        // unbounded buffer fed by the network is how a headset runs out of
        // memory an hour into a session.
        const int MaxLine = 1 << 20;
        byte[] read = new byte[8192];
        byte[] line = new byte[8192];
        int lineLength = 0;
        bool overflowing = false;

        while (_running)
        {
            TcpClient client = null;
            try
            {
                client = new TcpClient();
                client.NoDelay = true;
                client.Connect(host, port);
                NetworkStream stream = client.GetStream();
                _connected = true;
                lineLength = 0;
                overflowing = false;

                while (_running)
                {
                    int n = stream.Read(read, 0, read.Length);
                    if (n <= 0) break;                       // the PC closed it

                    for (int i = 0; i < n; i++)
                    {
                        byte b = read[i];
                        if (b == (byte)'\n')
                        {
                            if (!overflowing && lineLength > 0) Publish(line, lineLength);
                            lineLength = 0;
                            overflowing = false;
                            continue;
                        }
                        if (overflowing) continue;           // discard to the next newline
                        if (lineLength == line.Length)
                        {
                            if (line.Length >= MaxLine)
                            {
                                overflowing = true;
                                _oversized++;
                                continue;
                            }
                            Array.Resize(ref line, Math.Min(line.Length * 2, MaxLine));
                        }
                        line[lineLength++] = b;
                    }
                }
            }
            catch (Exception)
            {
                // Every failure here is the same event from this side's point of
                // view — the PC is not publishing — and it is a state, not an
                // error: the operator may simply not have started the session
                // yet. Retry quietly; the overlay reports the link is down.
            }
            finally
            {
                _connected = false;
                try { client?.Close(); } catch (Exception) { }
            }

            if (!_running) break;
            _reconnects++;
            Thread.Sleep(Math.Max(1, (int)(retrySeconds * 1000f)));
        }
    }

    private void Publish(byte[] line, int length)
    {
        lock (_lock)
        {
            if (_latest == null || _latest.Length < length) _latest = new byte[length];
            Buffer.BlockCopy(line, 0, _latest, 0, length);
            _latestLength = length;
            // Overwriting an unread packet is not a loss to report. It is the
            // whole design: the older one described a world that no longer
            // exists, and drawing it would be worse than skipping it.
            _unread = true;
            _packets++;
        }
        Interlocked.Exchange(ref _lastArrivalTicks, Clock.ElapsedTicks);
    }
}
