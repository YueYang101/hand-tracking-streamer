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
