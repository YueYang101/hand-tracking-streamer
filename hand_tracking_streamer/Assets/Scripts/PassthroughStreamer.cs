// PassthroughStreamer.cs — the video channel of the forked Hand Tracking Streamer.
//
// Drop into hand_tracking_streamer/Assets/Scripts/ and attach to one GameObject
// in the scene. Wire `m_cameraAccess` to a PassthroughCameraAccess component
// (MRUK v81+); everything else has a working default.
//
// Wire format: docs/quest-app-protocol.md §2. The 92-byte header written by
// BuildFrame() is mirrored byte for byte by
// quest/passthrough_stream.py::decode_header — there is no runtime negotiation,
// so the two change together or not at all.
//
// ---------------------------------------------------------------------------
// The texture is a RenderTexture on device — this file's first version was not
// ---------------------------------------------------------------------------
// Session 20260726_201405 recorded 1803 hand-pose frames and ZERO video frames
// while the camera was demonstrably open on the headset the whole time. The
// cause was one line here:
//
//     if (!(m_cameraAccess.GetTexture() is Texture2D texture)) return;
//
// PassthroughCameraAccess.Play() allocates a plain Texture2D **only inside
// `#if UNITY_EDITOR`**. On a headset it allocates a RenderTexture and hands its
// native pointer to the capture plugin. So `GetTexture()` returns a
// RenderTexture on every build that can actually run — the editor branch is
// unreachable in practice, since PCA is not supported in XR Simulator at all.
// The pattern-match failed every frame, and because this class had no logging,
// it failed in complete silence.
//
// Two lessons are baked into the code below: the GPU texture needs a readback
// before it can be encoded, and a channel that can go quiet must say so.
//
// ---------------------------------------------------------------------------
// Intrinsics are in SENSOR pixels, not image pixels
// ---------------------------------------------------------------------------
// `Intrinsics.FocalLength` / `.PrincipalPoint` describe the full sensor
// (1280x1280 on Quest 3), while the delivered image is a centred crop-and-scale
// of it — see PassthroughCameraAccess.CalcSensorCropRegion, whose arithmetic
// ToImageSpaceIntrinsics() below mirrors exactly.
//
// Shipping the raw pair next to the image's own width/height describes a camera
// that does not exist. Measured on this headset (adb shell dumpsys media.camera,
// android.lens.intrinsicCalibration): fx = fy = 868.165, cx = 640.068,
// cy = 639.489, sensor 1280x1280. Requesting 1280x960 crops 160 rows off the
// top and bottom, so the true image-space cy is 479.5 — the uncorrected value
// puts the optical centre 160 px into the lower third of the frame, which biases
// every tag pose the PC solves.
//
// ---------------------------------------------------------------------------
// Why the frame still carries three timestamps
// ---------------------------------------------------------------------------
// The recorder has to put video and hand pose on ONE timeline. The telemetry
// lines are stamped with System.Diagnostics.Stopwatch (arbitrary epoch);
// PassthroughCameraAccess stamps frames on the Unix epoch. Sampling both at the
// same instant lets the PC express the capture instant in the Stopwatch domain:
//
//     device_ts = send_ns - (host_cam_ns - capture_ns)
//
// Without it the video is offset from the pose by the passthrough pipeline's
// latency — Meta documents 20–40 ms, and it varies — which is several frames of
// hand motion and cannot be removed afterwards.
//
// NOTE on `send_ns`: it is sampled at the same instant as `host_cam_ns`, NOT
// when the bytes actually leave. That is what the formula above requires — the
// two clocks must be read together for their difference to mean anything. With
// the asynchronous readback below, the real transmission happens a frame or two
// later; that delay is irrelevant, because every field in the header describes
// the capture instant and nothing downstream reads `send_ns` on its own.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using Meta.XR;
using UnityEngine;
using UnityEngine.Android;
using UnityEngine.Experimental.Rendering;   // GraphicsFormat
using UnityEngine.Rendering;

public class PassthroughStreamer : MonoBehaviour
{
    [Header("Camera")]
    [Tooltip("PassthroughCameraAccess component (MRUK v81+).")]
    [SerializeField] private PassthroughCameraAccess m_cameraAccess;

    [Header("Network")]
    [Tooltip("Video port. Needs its own: adb reverse tcp:8001 tcp:8001")]
    [SerializeField] private int m_port = 8001;

    [Header("Capture")]
    [Tooltip("Frames per second to encode and send. The camera itself runs at " +
             "60 Hz; what limits this is the JPEG encode on the main thread.")]
    [Range(1f, MaxCaptureHz)][SerializeField] private float m_captureHz = 30f;

    [Tooltip("JPEG quality. 80 is visually clean and roughly halves 95's size.")]
    [Range(40, 100)][SerializeField] private int m_quality = 80;

    [Tooltip("Frames buffered for the sender thread before new ones are dropped.")]
    [SerializeField] private int m_queueDepth = 4;

    [Tooltip("Reverse the row order before encoding. Insurance: the readback " +
             "convention cannot be tested in the editor because PCA does not " +
             "run there. A mirrored tag does not decode, so a wrong guess is " +
             "loud rather than subtle — and '!cmd video flip=1' fixes it " +
             "without a rebuild.")]
    [SerializeField] private bool m_flipVertical;

    // --- protocol constants (docs/quest-app-protocol.md §2.1) ---------------
    private const int HeaderSize = 92;
    private const ushort ProtocolVersion = 1;
    private const ushort FlagIntrinsicsValid = 1 << 0;
    private static readonly byte[] Magic = { (byte)'H', (byte)'T', (byte)'S', (byte)'V' };

    // Horizon OS v74+. HEADSET_CAMERA rather than android.permission.CAMERA:
    // the latter would also grant the avatar camera, which this never uses.
    private const string CameraPermission = "horizonos.permission.HEADSET_CAMERA";

    private static readonly double TicksToNs = 1_000_000_000.0 / Stopwatch.Frequency;

    //: One DateTime tick is 100 ns. Used to put Timestamp and UtcNow — both on
    //: the Unix epoch — into the nanoseconds the wire format carries.
    private const long NsPerTick = 100L;

    //: At most this many GPU readbacks in flight. One more than the encoder
    //: count, so every encoder can be busy while the next readback lands —
    //: fewer would idle a thread at 60 fps, more would only buy a backlog of
    //: stale images.
    private const int MaxPendingReadbacks = EncoderThreads + 1;

    //: Ceiling on the capture rate. 60 because that is the camera's own rate
    //: (Meta documents "data rate 60 Hz", and this headset's Camera2 minimum
    //: frame duration reads 16 666 666 ns), so asking for more cannot produce
    //: more — it would only re-send frames the staleness check already rejects.
    //:
    //: Reaching 60 is a different question from being allowed to ask for it,
    //: and the answer is CPU rather than bandwidth. Measured: one 1280x1280
    //: encode costs ~33 ms, so one encoder thread stops near 30 fps. The link
    //: is nowhere near it — this headset negotiates USB 2.0 and still moves
    //: 42.5 MB/s, against the ~13.5 MB/s that 60 fps of q80 needs. Hence
    //: EncoderThreads. StatusLine reports the measured encode cost and the
    //: achieved rate, so the ceiling stays a number rather than a guess.
    private const float MaxCaptureHz = 60f;

    //: Seconds between TCP connect attempts when the recorder is not listening.
    private const float ConnectRetryS = 1.0f;

    //: How many threads encode JPEGs in parallel.
    //:
    //: The link is not the limit and never was: this headset negotiates USB 2.0
    //: and still moves a measured 42.5 MB/s, while 60 fps of 1280x1280 q80 is
    //: about 13.5 MB/s — under a third of it. The hand-pose stream is ~70 KB/s
    //: and invisible next to either.
    //:
    //: The limit is CPU. One 1280x1280 encode costs 26-40 ms on device
    //: depending on how much detail the scene has, so a single encoder thread
    //: tops out near 30 fps no matter how much bandwidth is free.
    //:
    //: Three rather than two because the cost is scene-dependent, and it is the
    //: worst case that matters: at 40 ms two threads ceil at 50 fps, which is
    //: exactly where the camera itself was measured (~49 Hz), so a busy scene
    //: would have started dropping frames. Three lifts the encoder ceiling to
    //: 75 fps at that same cost and leaves the camera as the only limit — which
    //: is where a limit should be. The XR2 Gen 2 has the cores, and the main
    //: thread is not one of them.
    private const int EncoderThreads = 3;

    //: Frames held back waiting for an earlier one to finish encoding. With
    //: several encoders running, frame N+1 can finish before frame N — and a
    //: stream whose sequence numbers arrive shuffled looks to the recorder
    //: exactly like a stream that is dropping frames. Small because encode
    //: times are near-identical, so the reordering window is one or two frames.
    private const int ReorderWindow = 8;

    private TcpClient _tcp;
    private NetworkStream _stream;
    private Thread[] _senders = new Thread[0];
    private readonly object _sendLock = new object();
    private readonly System.Collections.Generic.Dictionary<uint, byte[]> _pendingFrames =
        new System.Collections.Generic.Dictionary<uint, byte[]>();
    private uint _nextSeqToSend;
    private readonly BlockingCollection<byte[]> _outbox =
        new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>());
    private readonly BlockingCollection<EncodeJob> _encodeQueue =
        new BlockingCollection<EncodeJob>(new ConcurrentQueue<EncodeJob>());

    private Texture2D _scratch;      // CPU-side staging for the encode
    private byte[] _rowBuffer;       // one row, for the optional vertical flip
    private int _pending;            // readbacks in flight
    private uint _seq;
    private float _timer;
    private volatile bool _running;
    private bool _permissionRequested;
    private float _nextStatsLog;
    private float _nextIdleLog;
    private float _nextConnectAt;
    private bool _loggedFirstFrame;

    // Diagnostics surfaced on the in-headset HUD, because a video channel that
    // silently sends nothing is the most likely failure and the least visible.
    public int FramesSent { get; private set; }
    public int FramesDropped { get; private set; }
    public int FramesSkippedStale { get; private set; }
    public string LastError { get; private set; } = "";

    /// <summary>Rolling mean JPEG encode cost, milliseconds on the main thread.</summary>
    /// <remarks>
    /// The number that decides the achievable capture rate, so it is measured
    /// rather than assumed. Anything approaching the frame budget is being paid
    /// out of the app's own frame time — and therefore out of hand tracking.
    /// </remarks>
    public float EncodeMs { get; private set; }

    /// <summary>Frames actually sent per second, over the last window.</summary>
    public float SentHz { get; private set; }

    /// <summary>The app's own frame rate — and therefore the hand-pose rate.</summary>
    /// <remarks>
    /// HandLandmarkStreamer writes a pose line from Update(), so whatever slows
    /// Update() slows the pose stream by exactly as much. Reported here because
    /// this component is the most likely thing to be slowing it.
    /// </remarks>
    public float AppHz { get; private set; }

    private int _sentAtWindow;
    private float _windowStart;

    /// <summary>Everything the header needs, sampled when the readback starts.</summary>
    /// <remarks>
    /// The readback completes a frame or two after the request. Carrying these
    /// along means the header still describes the instant the shutter opened,
    /// not the instant the pixels reached the CPU.
    /// </remarks>
    private readonly struct FrameStamp
    {
        public readonly uint Seq;
        public readonly ulong CaptureNs, HostCamNs, SendNs;
        public readonly Pose Pose;
        public readonly float[] Intrinsics;
        public readonly bool IntrinsicsValid;
        public readonly int Width, Height;

        public FrameStamp(uint seq, ulong captureNs, ulong hostCamNs, ulong sendNs,
                          Pose pose, float[] intrinsics, bool intrinsicsValid,
                          int width, int height)
        {
            Seq = seq; CaptureNs = captureNs; HostCamNs = hostCamNs; SendNs = sendNs;
            Pose = pose; Intrinsics = intrinsics; IntrinsicsValid = intrinsicsValid;
            Width = width; Height = height;
        }
    }

    /// <summary>AppManager's Camera toggle is on AND the app is streaming.</summary>
    private bool ShouldRun =>
        AppManager.Instance != null &&
        AppManager.Instance.isStreaming &&
        AppManager.Instance.StreamPassthrough;

    private void OnDestroy() => StopStreaming();

    private void Update()
    {
        if (!ShouldRun)
        {
            if (_running) StopStreaming();
            // Say why nothing is happening. The first thing anyone does when
            // no video arrives is grep the log for [PTS], and until now that
            // printed nothing at all before Start was pressed — which looks
            // exactly like a build that does not contain this file.
            if (Time.unscaledTime >= _nextIdleLog)
            {
                _nextIdleLog = Time.unscaledTime + 10f;
                var why = AppManager.Instance == null ? "no AppManager"
                        : !AppManager.Instance.isStreaming
                            ? "waiting for Start to be pressed in the headset"
                            : "the Camera toggle is off (!cmd video on)";
                UnityEngine.Debug.Log($"[PTS] idle: {why}. cam={CameraName}");
            }
            return;
        }

        if (m_cameraAccess == null)
        {
            Fail("PassthroughCameraAccess is not wired up in the scene");
            return;
        }

        if (!Permission.HasUserAuthorizedPermission(CameraPermission))
        {
            if (!_permissionRequested)
            {
                _permissionRequested = true;
                UnityEngine.Debug.Log("[PTS] requesting " + CameraPermission);
                Permission.RequestUserPermission(CameraPermission);
            }
            Fail("waiting for headset-camera permission");
            return;
        }

        // Back off between connect attempts. StartStreaming does a BLOCKING
        // TcpClient.Connect, and Update runs at 72-90 Hz: with nothing
        // listening on the PC that is a connect attempt every frame, each one
        // stalling the main thread — which is the hand-pose thread — on a
        // syscall that can only fail. One attempt a second finds the recorder
        // just as fast and costs nothing while it is absent.
        if (!_running)
        {
            if (Time.unscaledTime < _nextConnectAt) return;
            _nextConnectAt = Time.unscaledTime + ConnectRetryS;
            if (!StartStreaming()) return;
        }
        LogStatsPeriodically();
        if (!m_cameraAccess.IsPlaying) return;

        // Accumulate against the period and SUBTRACT it below rather than
        // zeroing, so the leftover carries into the next frame.
        //
        // Zeroing quantises the capture rate to the app's frame rate: at 72 Hz
        // the frame is 13.89 ms, so a 16.67 ms period is only ever reached on
        // every second frame and the true ceiling is 36 fps, not the 60 asked
        // for. Measured on device before this: "29.6/60 Hz" — 36 minus the
        // staleness skips below. Carrying the remainder fires 5 times in every
        // 6 app frames, which is exactly 60.
        // At the camera's own rate the timer can only lose frames, so skip it.
        //
        // The gate exists to capture LESS often than the camera produces. When
        // the target is the camera's rate, the two are the same ~60 Hz but they
        // are not phase-locked, so the timer's firing instants and the camera's
        // fresh-frame instants drift past each other and every near-miss is a
        // frame thrown away. Measured: 53/60 with the timer, and the staleness
        // counter climbing the whole time. Capturing on every fresh exposure
        // instead gives exactly what the camera produces, which is the most
        // anyone can ask for.
        var period = 1f / Mathf.Max(1f, m_captureHz);
        var everyFreshFrame = m_captureHz >= MaxCaptureHz;
        _timer += Time.deltaTime;
        if (!everyFreshFrame && _timer < period) return;

        // Encoding the same camera frame twice would put two rows in raw.rrd
        // with different device_ts for one exposure — a duplicate that looks
        // like real data. The component tells us; ask it.
        //
        // The staleness test comes BEFORE the timer is cleared, deliberately.
        // The camera runs at 60 Hz and the app renders at 72–90, so roughly a
        // third of frames carry no new exposure; clearing the timer first would
        // charge each of those a full capture period and silently deliver about
        // two thirds of the requested rate.
        if (!m_cameraAccess.IsUpdatedThisFrame)
        {
            FramesSkippedStale++;
            return;
        }
        // Subtract, never zero — see the note above the accumulator.
        // Clamped so a long stall (a hitch, or the app being paused)
        // cannot bank credit for a burst of back-to-back captures.
        _timer = everyFreshFrame ? 0f : Mathf.Min(_timer - period, period);

        CaptureAndQueue();
    }

    // -----------------------------------------------------------------------
    // capture
    // -----------------------------------------------------------------------
    private void CaptureAndQueue()
    {
        var texture = m_cameraAccess.GetTexture();
        if (texture == null)
        {
            Fail("camera texture unavailable");
            return;
        }

        if (_pending >= MaxPendingReadbacks)
        {
            FramesDropped++;
            return;
        }

        // Read the two clocks as close together as possible, and read them
        // BEFORE the readback: everything after this point costs milliseconds
        // that would otherwise be charged to the pipeline latency.
        var captureNs = ToUnixNs(m_cameraAccess.Timestamp);
        var hostCamNs = ToUnixNs(DateTime.UtcNow);
        var sendNs = (ulong)(Stopwatch.GetTimestamp() * TicksToNs);

        // Already resolved at the capture timestamp by MRUK — this is not the
        // pose "now", which is what makes the frame self-describing.
        var pose = m_cameraAccess.GetCameraPose();

        var res = m_cameraAccess.CurrentResolution;
        if (res.x <= 0 || res.y <= 0)
        {
            Fail("camera resolution is not published yet");
            return;
        }

        var intrinsics = ToImageSpaceIntrinsics(out var intrinsicsValid);
        var stamp = new FrameStamp(_seq++, captureNs, hostCamNs, sendNs,
                                   pose, intrinsics, intrinsicsValid, res.x, res.y);

        // The texture lives in GPU memory; EncodeToJPG needs it in CPU memory.
        // AsyncGPUReadback does that without blocking the render thread, which
        // matters more here than anywhere else in the app: a stall in Update()
        // is dropped HAND POSE, and that is the stream being protected.
        if (SystemInfo.supportsAsyncGPUReadback)
        {
            _pending++;
            AsyncGPUReadback.Request(texture, 0, TextureFormat.RGBA32,
                                     req => OnReadback(req, stamp));
            return;
        }

        // Fallback for a device without async readback: synchronous ReadPixels.
        // It stalls, so it is the second choice, but a stalled 10 Hz capture
        // still beats no video at all.
        var rt = texture as RenderTexture;
        if (rt == null)
        {
            Fail("texture is neither async-readable nor a RenderTexture");
            return;
        }
        EnsureScratch(res.x, res.y);
        var prev = RenderTexture.active;
        try
        {
            RenderTexture.active = rt;
            _scratch.ReadPixels(new Rect(0, 0, res.x, res.y), 0, 0, false);
            _scratch.Apply(false);
        }
        finally
        {
            RenderTexture.active = prev;
        }
        if (m_flipVertical) FlipScratchRows();
        EncodeAndQueue(stamp);
    }

    private void OnReadback(AsyncGPUReadbackRequest req, FrameStamp stamp)
    {
        _pending = Mathf.Max(0, _pending - 1);
        if (!_running) return;               // stopped while this was in flight
        if (req.hasError)
        {
            Fail("GPU readback failed");
            return;
        }

        // Copy the pixels out and hand them to the sender thread. The copy is
        // the ONLY main-thread work left in the video path — measured ~1 ms for
        // 6.5 MB against the 33 ms the encode used to cost here.
        //
        // The NativeArray is only valid for the duration of this callback, so
        // the copy is not optional; what is optional is where the JPEG gets
        // made, and it must not be here. See SenderLoop.
        try
        {
            var data = req.GetData<byte>();
            var pixels = RentBuffer(data.Length);
            data.CopyTo(pixels);
            if (!Enqueue(new EncodeJob(stamp, pixels, data.Length)))
            {
                ReturnBuffer(pixels);
                FramesDropped++;
            }
        }
        catch (Exception ex)
        {
            Fail("readback copy failed: " + ex.Message);
        }
    }

    /// <summary>Synchronous fallback path: encode on the main thread.</summary>
    private void EncodeAndQueue(FrameStamp stamp)
    {
        byte[] jpeg;
        var encodeStart = Stopwatch.GetTimestamp();
        try
        {
            jpeg = _scratch.EncodeToJPG(m_quality);
        }
        catch (Exception ex)
        {
            Fail("encode failed: " + ex.Message);
            return;
        }
        RecordEncodeMs(encodeStart);
        if (jpeg == null || jpeg.Length == 0)
        {
            Fail("encode produced no bytes");
            return;
        }

        var frame = BuildFrame(stamp, jpeg);

        // Bounded by hand: BlockingCollection's own bound would BLOCK the
        // caller, which is the one thing that must not happen. A dropped video
        // frame is visible to the PC as a gap in the sequence numbers.
        if (_outbox.Count >= m_queueDepth)
        {
            FramesDropped++;
            return;
        }
        _outbox.Add(frame);

        if (!_loggedFirstFrame)
        {
            _loggedFirstFrame = true;
            var i = stamp.Intrinsics;
            UnityEngine.Debug.Log(
                $"[PTS] first frame queued: {stamp.Width}x{stamp.Height} " +
                $"jpeg={jpeg.Length}B intrinsics={(stamp.IntrinsicsValid ? "valid" : "INVALID")} " +
                $"fx={i[0]:F2} fy={i[1]:F2} cx={i[2]:F2} cy={i[3]:F2} " +
                $"latency={(long)(stamp.HostCamNs - stamp.CaptureNs) / 1_000_000L}ms");
        }
    }

    private void EnsureScratch(int width, int height)
    {
        if (_scratch != null && _scratch.width == width && _scratch.height == height) return;
        if (_scratch != null) Destroy(_scratch);
        _scratch = new Texture2D(width, height, TextureFormat.RGBA32, false);
        _rowBuffer = null;
        UnityEngine.Debug.Log($"[PTS] staging texture {width}x{height}");
    }

    /// <summary>Reverse the row order of the staging texture in place.</summary>
    private void FlipScratchRows()
    {
        var data = _scratch.GetRawTextureData<byte>();
        var stride = _scratch.width * 4;
        if (_rowBuffer == null || _rowBuffer.Length != stride) _rowBuffer = new byte[stride];
        for (int top = 0, bottom = _scratch.height - 1; top < bottom; top++, bottom--)
        {
            var a = top * stride;
            var b = bottom * stride;
            for (var i = 0; i < stride; i++) _rowBuffer[i] = data[a + i];
            for (var i = 0; i < stride; i++) data[a + i] = data[b + i];
            for (var i = 0; i < stride; i++) data[b + i] = _rowBuffer[i];
        }
        _scratch.Apply(false);
    }

    /// <summary>A Unix-epoch DateTime to nanoseconds since that epoch.</summary>
    /// <remarks>
    /// Both <c>PassthroughCameraAccess.Timestamp</c> and <c>DateTime.UtcNow</c>
    /// are on the Unix epoch, so their difference is the pipeline latency and
    /// needs no JNI, no monotonic clock, and no assumption about which Android
    /// clock the camera uses.
    /// </remarks>
    private static ulong ToUnixNs(DateTime t)
    {
        var ticks = (t - DateTime.UnixEpoch).Ticks;
        return ticks <= 0 ? 0UL : (ulong)ticks * NsPerTick;
    }

    /// <summary>Sensor-space intrinsics rebased onto the delivered image.</summary>
    /// <remarks>
    /// Mirrors PassthroughCameraAccess.CalcSensorCropRegion(): the image is the
    /// largest centred region of the sensor with the image's aspect ratio,
    /// scaled to the image's pixel dimensions. See the note at the top of this
    /// file for the 160-pixel error the unconverted version shipped.
    /// </remarks>
    private float[] ToImageSpaceIntrinsics(out bool valid)
    {
        valid = false;
        try
        {
            var intr = m_cameraAccess.Intrinsics;
            var res = m_cameraAccess.CurrentResolution;
            var sensor = intr.SensorResolution;
            if (res.x <= 0 || res.y <= 0 || sensor.x <= 0 || sensor.y <= 0)
                return new float[6];

            var scale = new Vector2((float)res.x / sensor.x, (float)res.y / sensor.y);
            scale /= Mathf.Max(scale.x, scale.y);
            var cropW = sensor.x * scale.x;
            var cropH = sensor.y * scale.y;
            var cropX = sensor.x * (1f - scale.x) * 0.5f;
            var cropY = sensor.y * (1f - scale.y) * 0.5f;

            // Sensor pixels per image pixel. 1.0 whenever the image is
            // delivered at the crop's native size, which is the common case.
            var sx = cropW / res.x;
            var sy = cropH / res.y;

            var values = new[]
            {
                intr.FocalLength.x / sx,
                intr.FocalLength.y / sy,
                (intr.PrincipalPoint.x - cropX) / sx,
                (intr.PrincipalPoint.y - cropY) / sy,
                (float)res.x, (float)res.y,
            };
            // Zeros mean "not published yet" — true for a frame or two after
            // start and after a resolution change. Sending them with the valid
            // flag set would describe a camera with no focal length.
            valid = values[0] > 1f && values[1] > 1f;
            return values;
        }
        catch
        {
            return new float[6];
        }
    }

    // -----------------------------------------------------------------------
    // wire format (docs/quest-app-protocol.md §2.1)
    // -----------------------------------------------------------------------
    private static byte[] BuildFrame(FrameStamp s, byte[] jpeg)
    {
        var buffer = new byte[HeaderSize + jpeg.Length];
        using (var ms = new MemoryStream(buffer))
        using (var w = new BinaryWriter(ms))
        {
            // BinaryWriter is little-endian on every platform Unity targets,
            // which is what the "<" in the Python struct format expects.
            w.Write(Magic);                                    //  0  4
            w.Write(ProtocolVersion);                          //  4  2
            w.Write((ushort)(s.IntrinsicsValid ? FlagIntrinsicsValid : 0)); // 6 2
            w.Write(s.Seq);                                    //  8  4
            w.Write(s.CaptureNs);                              // 12  8
            w.Write(s.HostCamNs);                              // 20  8
            w.Write(s.SendNs);                                 // 28  8

            // Unity left-handed, deliberately unconverted: the wrist and head
            // poses go out in the same convention and the PC converts all three
            // with one function. Converting here would mirror the camera
            // against the hand it is meant to be measured with.
            w.Write(s.Pose.position.x);                        // 36 28
            w.Write(s.Pose.position.y);
            w.Write(s.Pose.position.z);
            w.Write(s.Pose.rotation.x);
            w.Write(s.Pose.rotation.y);
            w.Write(s.Pose.rotation.z);
            w.Write(s.Pose.rotation.w);

            for (var i = 0; i < 6; i++)                        // 64 24
                w.Write(s.Intrinsics != null && i < s.Intrinsics.Length ? s.Intrinsics[i] : 0f);

            w.Write((uint)jpeg.Length);                        // 88  4
        }
        Buffer.BlockCopy(jpeg, 0, buffer, HeaderSize, jpeg.Length);
        return buffer;
    }

    // -----------------------------------------------------------------------
    // transport
    // -----------------------------------------------------------------------
    private bool StartStreaming()
    {
        var ip = AppManager.Instance.ServerIP;
        try
        {
            _tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true, SendTimeout = 2000 };
            _tcp.Connect(ip, m_port);
            _stream = _tcp.GetStream();
        }
        catch (Exception ex)
        {
            Fail($"video connect to {ip}:{m_port} failed: {ex.Message}");
            CloseSocket();
            // Not fatal for the app: telemetry keeps streaming without video,
            // and the recorder reports the camera as "not sending" — a state an
            // operator can act on, rather than an ended session.
            return false;
        }

        _running = true;
        LastError = "";
        _loggedFirstFrame = false;
        UnityEngine.Debug.Log($"[PTS] connected to {ip}:{m_port}, " +
                              $"async readback={SystemInfo.supportsAsyncGPUReadback}, " +
                              $"flip={m_flipVertical}, {m_captureHz} Hz q={m_quality}");
        lock (_sendLock) { _pendingFrames.Clear(); _nextSeqToSend = _seq; }
        _senders = new Thread[Mathf.Max(1, EncoderThreads)];
        for (var i = 0; i < _senders.Length; i++)
        {
            _senders[i] = new Thread(SenderLoop)
            {
                IsBackground = true, Name = $"hts-video-encode-{i}"
            };
            _senders[i].Start();
        }
        return true;
    }

    /// <summary>Encode and send, off the main thread. Where the 33 ms went.</summary>
    /// <remarks>
    /// Measured on device before this moved: EncodeToJPG of a 1280x1280 frame
    /// cost **33 ms**, and it ran in the AsyncGPUReadback callback — which is a
    /// main-thread callback. At the 16 fps the app was managing that is 540 ms
    /// of every second, 54% of the main thread, spent making JPEGs.
    ///
    /// That is not a video problem, it is a *hand tracking* problem. The pose
    /// stream is written from Update(), so the app's frame rate is the hand
    /// rate: the headset reported 32 Hz against a nominal 70, and a simple model
    /// (72 Hz budget minus the encode load) predicts 36 Hz. The video rate was
    /// the visible symptom; the damage was to the stream this rig exists to
    /// record.
    ///
    /// ImageConversion.EncodeArrayToJPG works on a plain managed array and
    /// touches no Texture and no graphics device, which is what makes it safe
    /// here — unlike Texture2D.EncodeToJPG, which does. If it ever throws on
    /// this thread the catch below records it and the channel stops rather than
    /// silently corrupting frames.
    /// </remarks>
    private void SenderLoop()
    {
        try
        {
            while (_running)
            {
                if (!_encodeQueue.TryTake(out var job, 250))
                {
                    // Nothing to encode; still drain any frame the fallback
                    // path queued ready-made.
                    if (_outbox.TryTake(out var ready, 0))
                    {
                        lock (_sendLock)
                        {
                            _stream.Write(ready, 0, ready.Length);
                            FramesSent++;
                        }
                    }
                    continue;
                }

                var started = Stopwatch.GetTimestamp();
                byte[] jpeg;
                try
                {
                    if (m_flipVertical) FlipRows(job.Pixels, job.Stamp.Width, job.Stamp.Height);
                    jpeg = ImageConversion.EncodeArrayToJPG(
                        job.Pixels, GraphicsFormat.R8G8B8A8_SRGB,
                        (uint)job.Stamp.Width, (uint)job.Stamp.Height, 0, m_quality);
                }
                finally
                {
                    ReturnBuffer(job.Pixels);
                }
                RecordEncodeMs(started);

                // null means "this sequence number will never arrive" — the
                // reorder buffer has to be told, or it waits for it forever.
                if (jpeg == null || jpeg.Length == 0) FramesDropped++;
                Deliver(job.Stamp.Seq, jpeg == null || jpeg.Length == 0
                                       ? null : BuildFrame(job.Stamp, jpeg));
            }
        }
        catch (Exception ex)
        {
            LastError = "video send failed: " + ex.Message;
            UnityEngine.Debug.LogWarning("[PTS] " + LastError);
            _running = false;
        }
    }

    /// <summary>Hand a finished frame to the socket, in sequence order.</summary>
    /// <remarks>
    /// Several encoders run at once, so frame N+1 routinely finishes before
    /// frame N. Writing them as they finish would shuffle the sequence numbers,
    /// and the recorder counts a sequence that skips as a *dropped frame* — so a
    /// perfectly healthy stream would report itself as lossy.
    ///
    /// The lock does double duty: it guards the buffer and it serialises the
    /// socket writes, which a single NetworkStream needs anyway.
    ///
    /// If the window fills, the oldest held frame is released even though its
    /// predecessor never came. That predecessor was genuinely lost — dropped at
    /// enqueue, or a failed encode — and blocking the live stream forever
    /// waiting for it would turn one lost frame into a dead channel.
    /// </remarks>
    private void Deliver(uint seq, byte[] frame)
    {
        lock (_sendLock)
        {
            _pendingFrames[seq] = frame;

            while (_pendingFrames.Count > 0)
            {
                if (!_pendingFrames.TryGetValue(_nextSeqToSend, out var next))
                {
                    if (_pendingFrames.Count <= ReorderWindow) break;
                    // Give up on the missing one and resync to the oldest held.
                    var oldest = uint.MaxValue;
                    foreach (var key in _pendingFrames.Keys)
                        if (key < oldest) oldest = key;
                    _nextSeqToSend = oldest;
                    continue;
                }

                _pendingFrames.Remove(_nextSeqToSend);
                _nextSeqToSend++;
                if (next == null) continue;             // known-lost, skip it
                _stream.Write(next, 0, next.Length);
                FramesSent++;
            }
        }
    }

    // -----------------------------------------------------------------------
    // encode queue + buffer pool
    // -----------------------------------------------------------------------
    private readonly struct EncodeJob
    {
        public readonly FrameStamp Stamp;
        public readonly byte[] Pixels;
        public readonly int Length;
        public EncodeJob(FrameStamp stamp, byte[] pixels, int length)
        {
            Stamp = stamp; Pixels = pixels; Length = length;
        }
    }

    /// <summary>Queue a job unless the encoder is already behind.</summary>
    private bool Enqueue(EncodeJob job)
    {
        if (_encodeQueue.Count >= m_queueDepth) return false;
        _encodeQueue.Add(job);
        return true;
    }

    // A 1280x1280 RGBA frame is 6.5 MB. Allocating one per frame at 30 Hz is
    // ~200 MB/s of garbage, which on a mobile GC costs more than it saves, so
    // the buffers go back into a small free list instead.
    private readonly ConcurrentBag<byte[]> _bufferPool = new ConcurrentBag<byte[]>();
    private int _bufferBytes;

    private byte[] RentBuffer(int length)
    {
        if (length != _bufferBytes)          // resolution changed; start over
        {
            while (_bufferPool.TryTake(out _)) { }
            _bufferBytes = length;
        }
        return _bufferPool.TryTake(out var buffer) ? buffer : new byte[length];
    }

    private void ReturnBuffer(byte[] buffer)
    {
        if (buffer != null && buffer.Length == _bufferBytes && _bufferPool.Count < 4)
            _bufferPool.Add(buffer);
    }

    private void RecordEncodeMs(long startTicks)
    {
        // Rolling average rather than the last value: the encode cost varies
        // with scene detail (a busy room compresses worse than a blank wall),
        // and a single sample would jump around too much to set a rate from.
        var ms = (float)((Stopwatch.GetTimestamp() - startTicks) * TicksToNs) / 1e6f;
        EncodeMs = EncodeMs <= 0f ? ms : EncodeMs * 0.9f + ms * 0.1f;
    }

    /// <summary>Reverse row order in a raw RGBA buffer, in place.</summary>
    private static void FlipRows(byte[] pixels, int width, int height)
    {
        var stride = width * 4;
        var scratch = new byte[stride];
        for (int top = 0, bottom = height - 1; top < bottom; top++, bottom--)
        {
            Buffer.BlockCopy(pixels, top * stride, scratch, 0, stride);
            Buffer.BlockCopy(pixels, bottom * stride, pixels, top * stride, stride);
            Buffer.BlockCopy(scratch, 0, pixels, bottom * stride, stride);
        }
    }

    public void StopStreaming()
    {
        if (_running) UnityEngine.Debug.Log("[PTS] stopping. " + StatusLine());
        _running = false;
        var senders = _senders;
        _senders = new Thread[0];
        foreach (var sender in senders)
            if (sender != null && sender.IsAlive) sender.Join(500);
        lock (_sendLock) _pendingFrames.Clear();
        while (_outbox.TryTake(out _)) { }
        while (_encodeQueue.TryTake(out var job)) ReturnBuffer(job.Pixels);
        CloseSocket();
    }

    private void CloseSocket()
    {
        try { _stream?.Close(); } catch { }
        try { _tcp?.Close(); } catch { }
        _stream = null;
        _tcp = null;
    }

    // -----------------------------------------------------------------------
    // diagnostics
    // -----------------------------------------------------------------------
    /// <summary>Record an error and log it, but only when it changes.</summary>
    /// <remarks>
    /// Update() runs at 72–90 Hz, so an unguarded log here would emit thousands
    /// of identical lines a second and push everything else out of logcat —
    /// which is its own kind of silence.
    /// </remarks>
    private void Fail(string message)
    {
        if (LastError == message) return;
        LastError = message;
        UnityEngine.Debug.LogWarning("[PTS] " + message);
    }

    private void LogStatsPeriodically()
    {
        var now = Time.unscaledTime;
        var dt = Time.unscaledDeltaTime;
        if (dt > 0f)
        {
            var hz = 1f / dt;
            AppHz = AppHz <= 0f ? hz : AppHz * 0.95f + hz * 0.05f;
        }
        if (_windowStart <= 0f) { _windowStart = now; _sentAtWindow = FramesSent; }
        var window = now - _windowStart;
        if (window >= 1f)
        {
            SentHz = (FramesSent - _sentAtWindow) / window;
            _windowStart = now;
            _sentAtWindow = FramesSent;
        }
        if (now < _nextStatsLog) return;
        _nextStatsLog = now + 5f;
        UnityEngine.Debug.Log("[PTS] " + StatusLine());
    }

    // -----------------------------------------------------------------------
    // runtime reconfiguration, driven from the PC (protocol §3)
    // -----------------------------------------------------------------------
    /// <summary>`!cmd video res=1280x1280 fps=10 quality=80`</summary>
    public void Configure(int width, int height, float fps, int quality)
    {
        if (fps > 0) m_captureHz = Mathf.Clamp(fps, 1f, MaxCaptureHz);
        if (quality > 0) m_quality = Mathf.Clamp(quality, 40, 100);
        if (width > 0 && height > 0 && m_cameraAccess != null)
        {
            // A resolution change restarts the camera, so the intrinsics go
            // stale for a frame or two — ToImageSpaceIntrinsics clears the
            // valid flag until they come back and the PC keeps the last good
            // set.
            m_cameraAccess.RequestedResolution = new Vector2Int(width, height);
        }
        UnityEngine.Debug.Log($"[PTS] configured {m_captureHz} Hz q={m_quality} " +
                              $"res={width}x{height}");
    }

    /// <summary>`!cmd video flip=0|1`</summary>
    public void SetFlipVertical(bool on)
    {
        m_flipVertical = on;
        UnityEngine.Debug.Log($"[PTS] flip={on}");
    }

    /// <summary>`!cmd video camera=left|right` — switch eye without a rebuild.</summary>
    /// <remarks>
    /// Which camera is used is a *session* decision, not a build decision: the
    /// band goes on whichever wrist the subject is using, and the camera nearer
    /// that wrist sees the tag at less of an angle. Baking it into the APK meant
    /// a ten-minute rebuild to answer a question that takes one line to ask.
    ///
    /// MRUK reads CameraPosition in Play(), which OnEnable calls and OnDisable
    /// undoes, so toggling `enabled` is the supported way to re-open the other
    /// camera. The texture is destroyed and reallocated, and Intrinsics are
    /// republished — which the PC notices on its own, because it keys its camera
    /// model on the intrinsics rather than on a name.
    ///
    /// The two are distinguishable from the numbers alone, which is worth
    /// knowing when checking that this did what it said: on this headset the
    /// left camera reports cx = 640.07 and the right cx = 634.93.
    /// </remarks>
    public void SetCamera(bool right)
    {
        if (m_cameraAccess == null) { Fail("no PassthroughCameraAccess to switch"); return; }
        var wanted = right
            ? PassthroughCameraAccess.CameraPositionType.Right
            : PassthroughCameraAccess.CameraPositionType.Left;
        if (m_cameraAccess.CameraPosition == wanted && m_cameraAccess.enabled) return;

        m_cameraAccess.enabled = false;            // OnDisable -> Stop + free texture
        m_cameraAccess.CameraPosition = wanted;
        m_cameraAccess.enabled = true;             // OnEnable  -> Play on the new index
        // The staging texture belongs to the old resolution until the new camera
        // publishes one; EnsureScratch reallocates on the next frame anyway.
        UnityEngine.Debug.Log($"[PTS] camera={(right ? "right" : "left")}");
    }

    /// <summary>Which camera is open right now, for the status line.</summary>
    public string CameraName =>
        m_cameraAccess == null ? "none"
        : m_cameraAccess.CameraPosition == PassthroughCameraAccess.CameraPositionType.Right
            ? "right" : "left";

    public string StatusLine()
    {
        // app= is the number that matters most and is easiest to forget: the
        // hand pose is written from Update(), so the app's frame rate IS the
        // hand rate. If it sags when video is on, video is the cause.
        return $"video {(ShouldRun ? "on" : "off")} cam={CameraName} sent={FramesSent} " +
               $"{SentHz:F1}/{m_captureHz:F0} Hz encode={EncodeMs:F1}ms " +
               $"app={AppHz:F0}Hz dropped={FramesDropped} stale={FramesSkippedStale} " +
               $"q={_encodeQueue.Count}/{EncoderThreads}thr" +
               (string.IsNullOrEmpty(LastError) ? "" : $"\n{LastError}");
    }
}
