// MenuRecenter.cs — keep the menu where the wearer is actually looking.
//
// ---------------------------------------------------------------------------
// Why the old version left the menu behind
// ---------------------------------------------------------------------------
// It recentred exactly once, 0.5 s after Start, and never again. Two things go
// wrong with that, and both were reported from the headset:
//
//   * 0.5 s is a guess at how long head tracking takes to produce a real pose.
//     When it has not, Camera.main sits at the origin facing +Z and the menu is
//     placed relative to a pose that means nothing — so it lands somewhere
//     arbitrary and stays there.
//   * Even when the placement is right, it is right for one instant. Turn to
//     look at the band on your wrist, turn back, and the menu is off to one
//     side.
//
// So: wait for tracking to be real rather than for a fixed delay, and then keep
// following.
//
// ---------------------------------------------------------------------------
// Lazy follow, not head-locked
// ---------------------------------------------------------------------------
// "Locked to the centre of my view" is what people ask for and not what they
// want to use. A panel rigidly welded to the head cannot be looked *at* — the
// eyes never get to rest on it, every micro-movement drags it, and reading it
// makes people queasy. It is also impossible to point at: the target moves with
// the ray.
//
// What works, and what this does, is a deadzone. The menu stays put while it is
// comfortably within view, and only follows once the head has turned past
// `followDeadzoneDeg` — then it eases to the new position rather than snapping.
// Look down at your hand: the menu does not chase. Turn around: it comes with
// you.

using System.Collections;
using UnityEngine;

public class MenuRecenter : MonoBehaviour
{
    [Header("Placement")]
    [Tooltip("How far away from the head should the menu appear?")]
    public float distanceFromHead = 1.0f;

    [Tooltip("How high relative to the head? (0 = eye level, -0.2 = slightly below)")]
    public float heightOffset = -0.1f;

    [Header("Follow")]
    [Tooltip("Keep the menu in view as the head turns. Off = place once and stay.")]
    public bool follow = true;

    [Tooltip("Degrees the head may turn away before the menu follows. Small " +
             "values feel head-locked and are unpleasant to read; large values " +
             "let the menu drift out of view.")]
    [Range(5f, 90f)] public float followDeadzoneDeg = 32f;

    [Tooltip("Seconds for the menu to ease into its new place once it starts " +
             "moving. Snapping is jarring; too slow feels broken.")]
    [Range(0.05f, 1.5f)] public float followSmoothingS = 0.35f;

    //: How long to keep waiting for a usable head pose before placing the menu
    //: anyway. Better a menu in a mediocre spot than no menu at all.
    private const float TrackingTimeoutS = 5.0f;

    //: A head pose still at the origin is the "not tracking yet" state. Real
    //: poses are never exactly zero once the runtime has a fix.
    private const float OriginEpsilon = 1e-4f;

    private Vector3 _velocity;          // SmoothDamp state
    private bool _placed;

    private IEnumerator Start()
    {
        // Wait for a pose that means something, rather than for a fixed delay.
        var deadline = Time.unscaledTime + TrackingTimeoutS;
        while (Time.unscaledTime < deadline && !HasHeadPose()) yield return null;
        Recenter();
    }

    private static bool HasHeadPose()
    {
        var cam = Camera.main;
        return cam != null && cam.transform.position.sqrMagnitude > OriginEpsilon;
    }

    private void LateUpdate()
    {
        // LateUpdate, not Update: the head pose for this frame is applied by the
        // camera rig during Update, so following it from Update would always be
        // one frame stale — which reads as the menu lagging the head.
        if (!follow || !_placed) return;

        var cam = Camera.main;
        if (cam == null) return;

        var flatForward = Flatten(cam.transform.forward);
        if (flatForward.sqrMagnitude < OriginEpsilon) return;

        var toMenu = Flatten(transform.position - cam.transform.position);
        if (toMenu.sqrMagnitude < OriginEpsilon) return;

        if (Vector3.Angle(flatForward, toMenu) < followDeadzoneDeg) return;

        var target = TargetPosition(cam, flatForward);
        transform.position = Vector3.SmoothDamp(
            transform.position, target, ref _velocity, followSmoothingS);
        FaceHead(cam);
    }

    /// <summary>Put the menu in front of the wearer now. Also the manual reset.</summary>
    public void Recenter()
    {
        var cam = Camera.main;
        if (cam == null) return;

        var flatForward = Flatten(cam.transform.forward);
        if (flatForward.sqrMagnitude < OriginEpsilon) flatForward = Vector3.forward;

        transform.position = TargetPosition(cam, flatForward);
        _velocity = Vector3.zero;
        _placed = true;
        FaceHead(cam);
    }

    private Vector3 TargetPosition(Camera cam, Vector3 flatForward)
    {
        var pos = cam.transform.position + flatForward * distanceFromHead;
        pos.y += heightOffset;
        return pos;
    }

    private void FaceHead(Camera cam)
    {
        // Yaw only. Letting the panel pitch to face a head that is looking down
        // tips the text away from the eye and makes the far edge harder to read.
        var away = Flatten(transform.position - cam.transform.position);
        if (away.sqrMagnitude > OriginEpsilon) transform.rotation = Quaternion.LookRotation(away);
    }

    private static Vector3 Flatten(Vector3 v)
    {
        v.y = 0f;
        return v;
    }
}
