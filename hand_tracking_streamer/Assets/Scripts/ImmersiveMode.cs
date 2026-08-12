// ImmersiveMode.cs — opaque VR or passthrough, chosen at build and switchable live.
//
// The study protocol is **pure VR**: the operator sees the simulated bench and
// nothing else. The project plan is explicit that passthrough stays off, and
// the reason is not aesthetic — a real room visible behind a virtual table
// gives the operator depth cues that belong to the room and not to the task,
// and two participants in two different rooms are then not doing the same
// experiment.
//
// The app shipped with passthrough on, because it began life as a hand-tracking
// streamer where seeing the room was the point. So this component exists to set
// the mode deliberately rather than inherit it.
//
// WHY IT IS ALSO A RUNTIME TOGGLE
//
// Because the answer differs by what you are doing, and a rebuild is 15 minutes:
//
//   * bring-up wants passthrough ON — you can see your own hands next to the
//     robot's and judge whether the geometry is plausible at all;
//   * the study wants it OFF;
//   * and "VR versus MR" is a condition someone will eventually want to *run*,
//     at which point flipping it per trial has to cost nothing.
//
// So `!cmd passthrough on|off` reaches it over the control channel that is
// already open, and the serialized default is what the APK starts in.

using UnityEngine;

public class ImmersiveMode : MonoBehaviour
{
    [Tooltip("Start in opaque VR (passthrough off). This is the study "
           + "configuration. Turn it off for bring-up, when seeing the room "
           + "next to the robot is what you are checking.")]
    public bool immersiveOnStart = true;

    [Tooltip("Camera whose background becomes the void in immersive mode. Left "
           + "empty, Camera.main is used.")]
    public Camera targetCamera;

    [Tooltip("What the operator sees where the room used to be. Near-black "
           + "rather than pure black so the horizon is not a void the eye "
           + "cannot focus on, and dark so the lit bench carries the contrast.")]
    public Color voidColour = new Color(0.045f, 0.05f, 0.06f, 1f);

    /// <summary>True when passthrough is off — i.e. fully immersive VR.</summary>
    public bool Immersive { get; private set; }

    private static ImmersiveMode _instance;
    public static ImmersiveMode Instance => _instance;

    private void Awake()
    {
        _instance = this;
    }

    private void Start()
    {
        // Deferred to Start, not Awake: OVRManager sets itself up in its own
        // Awake and the order between two Awakes is not defined, so setting
        // passthrough from ours can be quietly overwritten by theirs.
        SetImmersive(immersiveOnStart);
    }

    /// <summary>Opaque VR when true, passthrough when false.</summary>
    public void SetImmersive(bool immersive)
    {
        Immersive = immersive;

        var manager = OVRManager.instance;
        if (manager != null)
        {
            manager.isInsightPassthroughEnabled = !immersive;
        }

        // The layer has to go too. Disabling passthrough on OVRManager stops
        // the system compositing the camera feed, but a live OVRPassthroughLayer
        // keeps requesting it — and the two disagreeing shows up as passthrough
        // that flickers back on, which reads as a driver bug.
        foreach (var layer in FindObjectsByType<OVRPassthroughLayer>(
                     FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            layer.enabled = !immersive;
        }

        var cam = targetCamera != null ? targetCamera : Camera.main;
        if (cam != null)
        {
            // Passthrough needs a transparent clear or the video never shows
            // through; immersive needs an opaque one or you are looking into
            // the graphics-driver's undefined background.
            cam.clearFlags = immersive ? CameraClearFlags.SolidColor
                                       : CameraClearFlags.SolidColor;
            cam.backgroundColor = immersive ? voidColour : Color.clear;
        }

        Debug.Log($"[Immersive] passthrough {(immersive ? "off (VR)" : "on (MR)")}");
    }
}
