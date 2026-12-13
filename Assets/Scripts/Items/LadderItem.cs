using System.Collections;
using UnityEngine;

[RequireComponent(typeof(DeliverHere.Player.Ladder))]
[RequireComponent(typeof(Rigidbody))]
public class LadderItem : EquippableItem
{
    [Header("Ladder Placement")]
    [Tooltip("Distance in front of the holder (along their flat forward) the ladder is placed.")]
    [SerializeField] private float placeDistance = 1f;
    [Tooltip("Height above the holder's position the ladder is released from, so it doesn't clip into the ground before falling.")]
    [SerializeField] private float dropHeight = 0.5f;

    [Header("Fall Timing")]
    [Tooltip("Layers considered 'ground' - only a collision with one of these triggers the forward tip.")]
    [SerializeField] private LayerMask groundMask = ~0;
    [Tooltip("Small delay after touching the ground before it starts to tip, purely for a natural 'thud, then topple' feel. 0 = instant.")]
    [SerializeField] private float tipDelayAfterLanding = 0.1f;
    [Tooltip("Small forward torque nudge given when it starts falling so it reliably tips forward instead of balancing indefinitely.")]
    [SerializeField] private float forwardTipTorque = 4f;
    [Tooltip("How long (seconds) the forward push is sustained before being released to pure physics.")]
    [SerializeField] private float tipPushDuration = 1f;

    [Header("Physics")]
    [Tooltip("Rigidbody used for the fall (optional, falls back to GetComponent).")]
    [SerializeField] private Rigidbody placedRigidbody;

    [Header("Networking")]
    [Tooltip("Disabled during the fall/tip sequence so NetworkTransform doesn't fight the Rigidbody's physics-driven rotation. Re-enabled once it settles.")]
    [SerializeField] private Unity.Netcode.Components.NetworkTransform fallNetworkTransform;

    [Header("Obstruction Avoidance")]
    [Tooltip("Layers considered solid obstructions (walls, props) when checking clearance in front of the holder.")]
    [SerializeField] private LayerMask obstructionMask = ~0;
    [Tooltip("Radius of the sphere cast used to check clearance, roughly matching the ladder's thickness.")]
    [SerializeField] private float obstructionCheckRadius = 0.25f;
    [Tooltip("Minimum distance to keep from a detected wall/obstruction so the ladder doesn't clip into it.")]
    [SerializeField] private float obstructionClearance = 0.3f;

    private bool _waitingForLanding;
    private bool _hasTipped;
    private bool _isTipping;
    private Vector3 _tipForward;
    private Vector3 _tipAxis;
    private DeliverHere.Player.Ladder _ladder;
    private HingeJoint _hinge;
    private float _tipPushTimer;

    private void Reset()
    {
        if (placedRigidbody == null) placedRigidbody = GetComponent<Rigidbody>();
    }

    private void Awake()
    {
        if (placedRigidbody == null) placedRigidbody = GetComponent<Rigidbody>();
        if (_ladder == null) _ladder = GetComponent<DeliverHere.Player.Ladder>();
        if (fallNetworkTransform == null) fallNetworkTransform = GetComponent<Unity.Netcode.Components.NetworkTransform>();
    }

    public override void OnUse(EquipmentManager holder)
    {
        if (!IsServer || holder == null) return;
        holder.UnequipCurrentServer(holder.LastLookForward);
    }

    protected override void OnEquipped(EquipmentManager holder)
    {
        base.OnEquipped(holder);

        // Being picked up mid-climb: kick any player currently climbing this ladder
        // back to normal movement immediately, instead of leaving them stuck
        // referencing a ladder that's now in someone's hand.
        if (_ladder != null)
            _ladder.ForceExitAnyClimbers();

        // Picked back up before it finished falling/tipping: clean up the hinge
        // and any in-progress fall state so re-dropping starts fresh.
        if (_hinge != null)
        {
            Destroy(_hinge);
            _hinge = null;
        }
        _waitingForLanding = false;
        _hasTipped = false;
        _isTipping = false;
        _tipPushTimer = 0f;

        // HandleUnequipped's base already re-enables this on drop, but make sure it's
        // left in a sane state if picked up mid-fall.
        if (fallNetworkTransform != null)
            fallNetworkTransform.enabled = true;
    }

    protected override void OnUnequipped(EquipmentManager previousHolder)
    {
        base.OnUnequipped(previousHolder);

        if (!IsServer || previousHolder == null) return;

        StartCoroutine(PlaceAndFall(previousHolder.transform, previousHolder.LastLookForward));
    }

    private IEnumerator PlaceAndFall(Transform holderTransform, Vector3 lookForward)
    {
        yield return null; // let EquipmentManager's own drop positioning run first

        if (holderTransform == null) yield break;

        Vector3 flatForward = lookForward;
        flatForward.y = 0f;
        if (flatForward.sqrMagnitude < 0.0001f) flatForward = holderTransform.forward;
        flatForward.Normalize();

        // Clamp the vertical drop height so we don't spawn inside a low ceiling/roof.
        // Cast upward from the holder's feet and shrink dropHeight to whatever
        // clearance actually exists above them.
        float resolvedDropHeight = dropHeight;
        if (Physics.SphereCast(holderTransform.position, obstructionCheckRadius, Vector3.up,
                out RaycastHit ceilingHit, dropHeight, obstructionMask, QueryTriggerInteraction.Ignore))
        {
            resolvedDropHeight = Mathf.Clamp(ceilingHit.distance - obstructionClearance, 0f, dropHeight);
        }

        Vector3 origin = holderTransform.position + Vector3.up * resolvedDropHeight;

        // Sphere-cast toward the look direction to avoid clipping through a nearby
        // wall/object - clamp the placement distance to whatever room is actually there.
        float resolvedDistance = placeDistance;
        if (Physics.SphereCast(origin, obstructionCheckRadius, flatForward, out RaycastHit hit,
                placeDistance, obstructionMask, QueryTriggerInteraction.Ignore))
        {
            resolvedDistance = Mathf.Clamp(hit.distance - obstructionClearance, 0f, placeDistance);
        }

        Vector3 targetPos = holderTransform.position + flatForward * resolvedDistance + Vector3.up * resolvedDropHeight;
        Quaternion targetRot = Quaternion.LookRotation(flatForward, Vector3.up);

        transform.SetPositionAndRotation(targetPos, targetRot);

        _tipForward = flatForward;
        _hasTipped = false;
        _waitingForLanding = true;

        if (placedRigidbody != null)
        {
            placedRigidbody.isKinematic = false;
            placedRigidbody.linearVelocity = Vector3.zero;
            placedRigidbody.angularVelocity = Vector3.zero;
            // Lock horizontal position + all rotation during the fall - it should
            // only ever free-fall straight down on Y. Any sideways nudge here is
            // physics depenetration/collision noise, not intended movement.
            placedRigidbody.constraints = RigidbodyConstraints.FreezePositionX
                                         | RigidbodyConstraints.FreezePositionZ
                                         | RigidbodyConstraints.FreezeRotationX
                                         | RigidbodyConstraints.FreezeRotationY
                                         | RigidbodyConstraints.FreezeRotationZ;
        }
    }

    private void OnCollisionEnter(Collision collision)
    {
        if (!IsServer || !_waitingForLanding || _hasTipped) return;

        // Only ground layers count as "landed" - ignore the holder's own collider,
        // other players, props, etc. on the way down.
        if (((1 << collision.gameObject.layer) & groundMask) == 0) return;

        _waitingForLanding = false;
        _hasTipped = true;

        if (tipDelayAfterLanding > 0f)
            StartCoroutine(TipAfterDelay(tipDelayAfterLanding));
        else
            BeginTip();
    }

    private IEnumerator TipAfterDelay(float delay)
    {
        yield return new WaitForSeconds(delay);
        BeginTip();
    }

    private void BeginTip()
    {
        if (placedRigidbody == null) return;

        // Release position + rotation on the fall axes now that it's landed,
        // but keep Y rotation locked so it topples forward only, never yaws sideways.
        placedRigidbody.constraints = RigidbodyConstraints.FreezeRotationY;

        _tipAxis = Vector3.Cross(Vector3.up, _tipForward);
        _tipPushTimer = tipPushDuration;
        _isTipping = true;
    }

    private void FixedUpdate()
    {
        if (!_isTipping) return;

        if (_tipPushTimer > 0f)
        {
            placedRigidbody.AddTorque(_tipAxis * forwardTipTorque, ForceMode.Force);
            _tipPushTimer -= Time.fixedDeltaTime;
        }
        else
        {
            _isTipping = false;
        }
    }
}