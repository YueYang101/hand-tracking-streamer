// SimulationRootController.cs — where the simulated world sits in the room.
//
// One transform, and everything MuJoCo owns hangs off it. Placing it is the
// whole of "calibration" in pure VR: the operator sits down, looks straight
// ahead, and the virtual bench is put in front of them at a comfortable
// distance and height.
//
// THE MISTAKE THIS CLASS EXISTS TO PREVENT
//
// Parenting the root to the camera. It is an easy thing to do — it puts the
// bench in front of the operator and keeps it there — and it is wrong in a way
// that is hard to name from inside the headset: the world becomes a HUD. Lean
// in and the table leans away; look down and it follows. There is no motion
// parallax, which is precisely the depth cue this whole VR front end exists to
// provide, and without it the operator is no better off than looking at a
// monitor. So the root is placed ONCE, in tracking space, and then left alone.
// Awake() checks the hierarchy and refuses to run if it is a child of a camera.
//
// WHY placement goes through one method
//
// SetWorldPose is the only way the root ever moves, and that is deliberate
// groundwork rather than tidiness. Today the pose comes from seated
// calibration. Later, if the virtual bench is to be aligned to a REAL bench —
// passthrough, an MRUK TABLE anchor — the pose comes from the anchor instead
// and nothing else in the project changes. Retrofitting that after the
// coordinate path is built means touching every transform in it; leaving the
// seam here costs one method.

using UnityEngine;

public class SimulationRootController : MonoBehaviour
{
    [Tooltip("The operator's head. Used only at calibration time — after that "
           + "this object does not follow it, which is the entire point.")]
    public Transform head;

    [Tooltip("How far in front of the operator's eyes the simulation's origin "
           + "sits, metres. The MuJoCo table centre is ~0.10 m beyond its origin, "
           + "so this puts the working area at a comfortable reach.")]
    public float forwardMetres = 0.55f;

    [Tooltip("How far BELOW the operator's eyes the simulation's origin sits. The "
           + "MuJoCo table top is 0.75 m above that origin, so 0.05 puts the "
           + "surface ~0.70 m under the eyes — a seated desk.")]
    public float dropMetres = 0.05f;

    [Tooltip("Restore the last calibration on start, so a session that is "
           + "interrupted does not begin with the bench in a new place.")]
    public bool restoreOnStart = true;

    private const string KeyPrefix = "SimRoot.";

    /// <summary>Whether a pose has been set this run (or restored).</summary>
    public bool Calibrated { get; private set; }

    private void Awake()
    {
        // The HUD trap, caught at startup rather than discovered by an operator
        // who cannot say what is wrong beyond "it feels flat".
        for (Transform p = transform.parent; p != null; p = p.parent)
        {
            if (p.GetComponent<Camera>() != null)
            {
                Debug.LogError(
                    $"[SimRoot] '{name}' is parented under camera '{p.name}'. The "
                    + "simulated world would follow the head like a HUD: no motion "
                    + "parallax, and leaning in would push the table away. Move it "
                    + "to the scene root.");
                enabled = false;
                return;
            }
        }

        if (restoreOnStart && LoadPose(out Vector3 p2, out Quaternion q))
        {
            SetWorldPose(p2, q);
        }
    }

    /// <summary>
    /// Place the simulated world. The single entry point — seated calibration
    /// calls it now, an MRUK table anchor could call it later, and nothing
    /// downstream needs to know which.
    /// </summary>
    public void SetWorldPose(Vector3 position, Quaternion rotation)
    {
        transform.SetPositionAndRotation(position, rotation);
        Calibrated = true;
    }

    /// <summary>
    /// Place the world so the robot's palm coincides with the operator's own.
    /// Returns how much of the required rotation was <i>not</i> yaw, in degrees.
    /// </summary>
    /// <remarks>
    /// This is what makes the robot feel like *your* hand rather than a hand
    /// across the room. Seated calibration puts the bench in front of you and
    /// leaves the robot wherever the simulator's home pose happens to be, which
    /// for a prosthesis study is the wrong relationship: you look down at your
    /// own hand and the thing you are driving is somewhere else.
    ///
    /// Rigidly — the table and the object move with the robot, so nothing about
    /// the *task* changes, only where the whole scene sits in the room.
    ///
    /// WHY THE PALM AND NOT THE WRIST
    ///
    /// The obvious anchor is the operator's wrist, because that is the pose the
    /// headset reports; the obvious partner for it is `hand_base_link`, because
    /// that is what the L20 hangs from. Both are wrong, and together they are
    /// wrong by **181 mm** — in every pose, permanently, which is why it reads
    /// as "the hand is not where my hand is" rather than as drift.
    ///
    /// `hand_base_link` is a mounting flange. It sits 148 mm behind the palm and
    /// its axes are turned 90° from it. The operator's wrist sits 93 mm behind
    /// *their* palm, on axes that roughly agree with it. Two unequal distances
    /// along two axes 90° apart: √(148² + 93²) ≈ 175 mm of the gap, and the
    /// asset's own small offsets make up the rest.
    ///
    /// The palm is also the only frame in which the two hands are *guaranteed*
    /// to agree, because it is the frame the control law equalises — see
    /// `Rig.apply_wrist` on the PC, which removes that flange offset on the way
    /// in. Align the palms and the alignment survives the operator rolling,
    /// pitching and reaching (measured: 0.0 mm through all of them). Align
    /// anything else and the error breathes as they turn their hand.
    ///
    /// WHY THE ROTATION IS CLAMPED TO YAW
    ///
    /// `operator.rotation · robot.rotation⁻¹` should already be a pure yaw, and
    /// on the real chain it is: the non-yaw residual measures 0.02°, which is
    /// the mocap weld's compliance and not a mapping error. Both hands share
    /// gravity, so there is nothing else for them to disagree about.
    ///
    /// It is clamped anyway, because the failure this replaced was a world that
    /// tipped with the operator's wrist and left every object rolling off the
    /// table — reported as "the view turns upside down, and the entire scene is
    /// moving". Gravity is the one thing the operator and the simulation already
    /// agree about, and no alignment gets to spend it.
    ///
    /// The discarded part is returned rather than dropped. A residual that is
    /// suddenly 20° is the cheapest available detector that the coordinate chain
    /// has broken somewhere, and measuring it costs nothing.
    /// </remarks>
    public float AlignPalms(Pose operatorPalm, Pose robotPalmLocal)
    {
        Quaternion required = operatorPalm.rotation
                            * Quaternion.Inverse(robotPalmLocal.rotation);
        Quaternion yaw = YawOnly(required);
        float residual = Quaternion.Angle(required, yaw);

        SetWorldPose(operatorPalm.position - yaw * robotPalmLocal.position, yaw);
        Debug.Log($"[SimRoot] palms aligned at {operatorPalm.position}, heading "
                + $"{yaw.eulerAngles.y:F1}°, non-yaw residual {residual:F2}°");
        return residual;
    }

    /// <summary>The yaw part of a rotation: what is left once gravity is kept.</summary>
    private static Quaternion YawOnly(Quaternion q)
    {
        Vector3 forward = q * Vector3.forward;
        forward.y = 0f;
        if (forward.sqrMagnitude < 1e-8f)
        {
            // The rotation's forward points straight up or down, so there is no
            // heading to read from it. Its up axis is then horizontal and
            // carries the same yaw — the same escape CalibrateSeated takes for
            // an operator who calibrates while looking at the ceiling.
            forward = q * Vector3.up;
            forward.y = 0f;
            if (forward.sqrMagnitude < 1e-8f) return Quaternion.identity;
        }
        return Quaternion.LookRotation(forward.normalized, Vector3.up);
    }

    /// <summary>
    /// Put the bench in front of wherever the operator is now looking.
    /// </summary>
    /// <remarks>
    /// Yaw only. Pitch and roll are discarded because gravity is the one thing
    /// the operator and the simulation already agree about: tilting the world
    /// with the head would mean an operator who calibrates while glancing down
    /// gets a bench that slopes, and every object on it rolls off. This is the
    /// same reasoning — and the same choice — as the hand mapping's `--align
    /// yaw` on the PC side.
    /// </remarks>
    public void CalibrateSeated()
    {
        if (head == null)
        {
            Debug.LogError("[SimRoot] no head transform; cannot calibrate.");
            return;
        }

        Vector3 forward = head.forward;
        forward.y = 0f;
        if (forward.sqrMagnitude < 1e-6f)
        {
            // Looking straight up or down: there is no heading to read, so keep
            // whatever we had rather than snapping to an arbitrary one.
            Debug.LogWarning("[SimRoot] head is vertical; keeping the previous heading.");
            forward = transform.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 1e-6f) forward = Vector3.forward;
        }
        forward.Normalize();

        Quaternion yaw = Quaternion.LookRotation(forward, Vector3.up);
        Vector3 origin = head.position + forward * forwardMetres + Vector3.down * dropMetres;
        SetWorldPose(origin, yaw);
        SavePose(origin, yaw);
        Debug.Log($"[SimRoot] calibrated at {origin}, heading {yaw.eulerAngles.y:F1}°");
    }

    private void SavePose(Vector3 p, Quaternion q)
    {
        PlayerPrefs.SetFloat(KeyPrefix + "px", p.x);
        PlayerPrefs.SetFloat(KeyPrefix + "py", p.y);
        PlayerPrefs.SetFloat(KeyPrefix + "pz", p.z);
        PlayerPrefs.SetFloat(KeyPrefix + "qx", q.x);
        PlayerPrefs.SetFloat(KeyPrefix + "qy", q.y);
        PlayerPrefs.SetFloat(KeyPrefix + "qz", q.z);
        PlayerPrefs.SetFloat(KeyPrefix + "qw", q.w);
        PlayerPrefs.Save();
    }

    private bool LoadPose(out Vector3 p, out Quaternion q)
    {
        p = Vector3.zero;
        q = Quaternion.identity;
        if (!PlayerPrefs.HasKey(KeyPrefix + "qw")) return false;
        p = new Vector3(PlayerPrefs.GetFloat(KeyPrefix + "px"),
                        PlayerPrefs.GetFloat(KeyPrefix + "py"),
                        PlayerPrefs.GetFloat(KeyPrefix + "pz"));
        q = new Quaternion(PlayerPrefs.GetFloat(KeyPrefix + "qx"),
                           PlayerPrefs.GetFloat(KeyPrefix + "qy"),
                           PlayerPrefs.GetFloat(KeyPrefix + "qz"),
                           PlayerPrefs.GetFloat(KeyPrefix + "qw"));
        // A stored quaternion that is not unit means the prefs were written by
        // an older build or edited by hand; identity is a safer answer than a
        // rotation that also scales.
        if (Mathf.Abs(1f - Quaternion.Dot(q, q)) > 1e-3f) q = Quaternion.identity;
        return true;
    }
}
