using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

public class LevelGenerator : NetworkBehaviour
{
    public static LevelGenerator Instance { get; private set; }

    [Header("Generation Settings")]
    [SerializeField] private int maxRooms = 15;
    [SerializeField] private int maxPlacementAttempts = 500;
    [SerializeField] private LayerMask roomBoundsLayer;

    [Header("Room Prefabs")]
    [Tooltip("Normal (non-delivery) room prefabs. Count toward maxRooms only.")]
    [SerializeField] private List<Room> roomPrefabs = new List<Room>();
    [SerializeField] private GameObject deadEndWallPrefab;

    [Header("Branching Settings")]
    [Tooltip("Rooms with this many doorways or more are considered 'high-branch' rooms and get extra weight early on.")]
    [SerializeField, Min(2)] private int highBranchDoorThreshold = 3;
    [Tooltip("Multiplier applied to high-branch rooms when picking the 2nd or 3rd normal room, to encourage early diverging paths.")]
    [SerializeField, Min(1f)] private float earlyBranchBoostMultiplier = 4f;
    [Tooltip("Max weight given to single-door (dead-end) room prefabs once generation is nearly complete. Scaled down heavily early in generation so paths stay open as long as possible.")]
    [SerializeField, Range(0.01f, 1f)] private float singleDoorRoomWeight = 0.15f;
    [Tooltip("How sharply single-door room eligibility ramps up near the end of generation. Higher = stays near-zero longer, then ramps up more suddenly in the final rooms.")]
    [SerializeField, Min(1f)] private float deadEndRampPower = 4f;

    [Header("Delivery Room Settings")]
    [Tooltip("Delivery room prefabs (must have deliveryZones assigned so Room.IsDeliveryRoom is true).")]
    [SerializeField] private List<Room> deliveryRoomPrefabs = new List<Room>();
    [Tooltip("Exact number of delivery rooms required every generated level. Does not count toward maxRooms.")]
    [SerializeField, Min(1)] private int requiredDeliveryRooms = 3;
    [Tooltip("Delivery rooms will only start being placed once this fraction of maxRooms normal rooms have spawned. A random value within [min,max] is rolled per level.")]
    [SerializeField, Range(0f, 1f)] private float deliveryStartThresholdMin = 0.8f;
    [SerializeField, Range(0f, 1f)] private float deliveryStartThresholdMax = 0.9f;

    private NetworkVariable<int> levelSeed = new NetworkVariable<int>(
        0,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly List<Transform> openSockets = new List<Transform>();
    private readonly List<Room> spawnedRooms = new List<Room>();
    private readonly Dictionary<Transform, Room> socketOwner = new Dictionary<Transform, Room>();
    private readonly List<Vector3> deliveryRoomPositions = new List<Vector3>();
    private System.Random prng;

    private int _normalRoomsSpawned = 0;
    private int _deliveryRoomsSpawned = 0;
    private int _deliveryStartNormalRoomCount; // computed per-level from the threshold range

    /// <summary>
    /// True once GenerateLevel() has finished running locally (on this peer).
    /// Both server and client set this independently after running their own generation pass.
    /// </summary>
    public bool IsGenerationComplete { get; private set; }

    /// <summary>
    /// Raised locally after this peer finishes generating the level.
    /// </summary>
    public event System.Action OnGenerationComplete;

    private void Awake()
    {
        Instance = this;
    }

    public override void OnNetworkSpawn()
    {
        Debug.Log($"[LevelGenerator] OnNetworkSpawn called. NetworkObjectId={NetworkObjectId}, IsServer={IsServer}, scene={gameObject.scene.name}, instanceId={GetInstanceID()}");
        levelSeed.OnValueChanged += OnSeedReceived;

        if (IsServer)
        {
            levelSeed.Value = UnityEngine.Random.Range(int.MinValue, int.MaxValue);
        }
        else if (levelSeed.Value != 0)
        {
            GenerateLevel(levelSeed.Value);
        }
    }

    public override void OnNetworkDespawn()
    {
        Debug.Log($"[LevelGenerator] OnNetworkDespawn called. NetworkObjectId={NetworkObjectId}, instanceId={GetInstanceID()}");
        levelSeed.OnValueChanged -= OnSeedReceived;
        if (Instance == this)
            Instance = null;
    }

    private void OnSeedReceived(int previousSeed, int newSeed)
    {
        if (newSeed != 0)
        {
            GenerateLevel(newSeed);
        }
    }

    public void GenerateLevel(int seed)
    {
        IsGenerationComplete = false;
        _normalRoomsSpawned = 0;
        _deliveryRoomsSpawned = 0;
        deliveryRoomPositions.Clear();

        if (StartingRoom.Instance == null)
        {
            Debug.LogError("[LevelGenerator] StartingRoom.Instance not found. " +
                "Make sure LevelGenerator lives in the level scene (loaded additively), not a persistent/bootstrap scene.");
            return;
        }

        if (deliveryRoomPrefabs == null || deliveryRoomPrefabs.Count == 0)
        {
            Debug.LogError("[LevelGenerator] No deliveryRoomPrefabs assigned; cannot satisfy requiredDeliveryRooms.");
            return;
        }

        ClearExistingLevel();
        prng = new System.Random(seed);

        // Roll a random point (80-90% of maxRooms by default) at which delivery rooms
        // become eligible to start spawning. Never before this, never at the very start.
        float thresholdFraction = Mathf.Lerp(deliveryStartThresholdMin, deliveryStartThresholdMax, (float)prng.NextDouble());
        _deliveryStartNormalRoomCount = Mathf.Clamp(Mathf.RoundToInt(maxRooms * thresholdFraction), 1, maxRooms);

        // 1. Hook into the existing Starting Room instead of instantiating one
        Room startRoom = StartingRoom.Instance;
        spawnedRooms.Add(startRoom);
        openSockets.AddRange(startRoom.doorwaySockets);
        foreach (var socket in startRoom.doorwaySockets)
            socketOwner[socket] = startRoom;

        int attempts = 0;

        // 2. MERGED generation loop. Normal rooms spawn until _normalRoomsSpawned reaches
        // _deliveryStartNormalRoomCount; only after that point do delivery rooms become
        // eligible to be picked, and they keep being picked (alongside normal rooms still
        // filling out to maxRooms) until requiredDeliveryRooms is satisfied.
        while ((_normalRoomsSpawned < maxRooms || _deliveryRoomsSpawned < requiredDeliveryRooms)
               && openSockets.Count > 0 && attempts < maxPlacementAttempts)
        {
            attempts++;

            bool deliveryEligibleNow = _normalRoomsSpawned >= _deliveryStartNormalRoomCount
                                       && _deliveryRoomsSpawned < requiredDeliveryRooms;

            int targetSocketIndex;
            Room candidatePrefab;

            if (deliveryEligibleNow)
            {
                // Spread delivery rooms apart from each other; skip sockets owned by delivery rooms.
                targetSocketIndex = SelectSpreadOutDeliveryTargetSocketIndex();
                if (targetSocketIndex < 0)
                {
                    // No eligible non-delivery-adjacent socket right now; fall back to normal room
                    // placement this iteration instead of stalling (we'll retry delivery next loop).
                    if (_normalRoomsSpawned >= maxRooms)
                    {
                        // Nothing else to do but bail if we also can't place more normal rooms.
                        Debug.LogWarning("[LevelGenerator] No eligible sockets remain to place delivery rooms (non-adjacency constraint). " +
                            $"Placed {_deliveryRoomsSpawned}/{requiredDeliveryRooms}.");
                        break;
                    }

                    targetSocketIndex = prng.Next(0, openSockets.Count);
                    candidatePrefab = PickNormalPrefabExcluding(socketOwner[openSockets[targetSocketIndex]].sourcePrefab);
                }
                else
                {
                    candidatePrefab = deliveryRoomPrefabs[prng.Next(0, deliveryRoomPrefabs.Count)];
                }
            }
            else
            {
                targetSocketIndex = prng.Next(0, openSockets.Count);
                Room targetRoomForNormal = socketOwner.TryGetValue(openSockets[targetSocketIndex], out var owner) ? owner : null;
                candidatePrefab = targetRoomForNormal != null ? PickNormalPrefabExcluding(targetRoomForNormal.sourcePrefab) : null;
            }

            if (candidatePrefab == null)
                continue;

            Transform targetSocket = openSockets[targetSocketIndex];
            if (!socketOwner.TryGetValue(targetSocket, out Room targetRoom))
            {
                Debug.LogWarning("[LevelGenerator] Socket missing owner mapping; skipping.");
                openSockets.RemoveAt(targetSocketIndex);
                continue;
            }

            Room candidateRoom = Instantiate(candidatePrefab, transform);
            candidateRoom.sourcePrefab = candidatePrefab;

            int newSocketIndex = prng.Next(0, candidateRoom.doorwaySockets.Count);
            Transform newSocket = candidateRoom.doorwaySockets[newSocketIndex];

            AlignRoomToSocket(candidateRoom.transform, newSocket, targetSocket);
            Physics.SyncTransforms();

            if (IsRoomOverlapping(candidateRoom))
            {
                DestroyImmediate(candidateRoom.gameObject);
                continue;
            }

            spawnedRooms.Add(candidateRoom);

            if (candidateRoom.IsDeliveryRoom)
            {
                _deliveryRoomsSpawned++;
                deliveryRoomPositions.Add(candidateRoom.transform.position);
            }
            else
            {
                _normalRoomsSpawned++;
            }

            openSockets.RemoveAt(targetSocketIndex);
            socketOwner.Remove(targetSocket);

            for (int i = 0; i < candidateRoom.doorwaySockets.Count; i++)
            {
                if (i != newSocketIndex)
                {
                    Transform remainingSocket = candidateRoom.doorwaySockets[i];
                    openSockets.Add(remainingSocket);
                    socketOwner[remainingSocket] = candidateRoom;
                }
            }
        }

        if (_deliveryRoomsSpawned < requiredDeliveryRooms)
        {
            Debug.LogError($"[LevelGenerator] Only placed {_deliveryRoomsSpawned}/{requiredDeliveryRooms} required delivery rooms " +
                "before running out of attempts/sockets. Consider more doorway sockets, fewer required rooms, or a larger starting layout.");
        }

        // 3. Seal all remaining unused doorways
        CapOpenDoorways();

        IsGenerationComplete = true;
        OnGenerationComplete?.Invoke();
    }

    /// <summary>
    /// Finds the open socket (excluding any owned by an already-placed delivery room,
    /// enforcing non-adjacency between delivery rooms) whose position maximizes the
    /// minimum distance to all previously placed delivery rooms. This spreads delivery
    /// rooms toward separate ends of the generated layout.
    /// Returns -1 if no eligible socket exists.
    /// </summary>
    private int SelectSpreadOutDeliveryTargetSocketIndex()
    {
        int bestIndex = -1;
        float bestScore = float.NegativeInfinity;

        for (int i = 0; i < openSockets.Count; i++)
        {
            Transform socket = openSockets[i];
            if (!socketOwner.TryGetValue(socket, out Room owner))
                continue;

            // Enforce non-adjacency: never branch a delivery room off another delivery room.
            if (owner.IsDeliveryRoom)
                continue;

            float score;
            if (deliveryRoomPositions.Count == 0)
            {
                // First delivery room: prefer sockets farthest from the starting room
                // so it doesn't end up right next to spawn.
                score = Vector3.Distance(socket.position, StartingRoom.Instance.transform.position);
            }
            else
            {
                // Subsequent delivery rooms: maximize the minimum distance to all
                // already-placed delivery rooms (classic farthest-point heuristic).
                float minDist = float.PositiveInfinity;
                foreach (var pos in deliveryRoomPositions)
                {
                    float d = Vector3.Distance(socket.position, pos);
                    if (d < minDist) minDist = d;
                }
                score = minDist;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    /// <summary>
    /// Picks a random NORMAL (non-delivery) room prefab, excluding the given prefab if possible.
    /// Weighted toward prefabs with more doorway sockets (quadratic bias), so single-door
    /// "dead end" rooms are rare and tend to show up late in a branch rather than early.
    /// When placing the 2nd or 3rd normal room overall, high-branch prefabs
    /// (doorCount >= highBranchDoorThreshold) get an additional multiplier to
    /// encourage the main path to diverge early.
    /// Returns null if no eligible normal prefab exists.
    /// </summary>
    private Room PickNormalPrefabExcluding(Room excludedPrefab)
    {
        List<Room> eligible = new List<Room>(roomPrefabs.Count);
        foreach (var prefab in roomPrefabs)
        {
            if (prefab == excludedPrefab) continue;
            eligible.Add(prefab);
        }

        if (eligible.Count == 0)
            return null;

        bool earlyBranchBoost = _normalRoomsSpawned == 1 || _normalRoomsSpawned == 2;

        // Progress toward the normal-room budget, 0 at start, 1 once maxRooms is reached.
        // Used to ramp single-door (dead-end) prefab eligibility up only near the very end,
        // so branching paths stay open as long as possible and dead ends are a "last resort"
        // rather than something that can prematurely close off a path early/mid generation.
        float progress = maxRooms > 0 ? Mathf.Clamp01((float)_normalRoomsSpawned / maxRooms) : 1f;
        float deadEndWeightScale = Mathf.Pow(progress, deadEndRampPower);

        float totalWeight = 0f;
        float[] weights = new float[eligible.Count];

        for (int i = 0; i < eligible.Count; i++)
        {
            int doorCount = eligible[i].doorwaySockets != null ? eligible[i].doorwaySockets.Count : 0;

            float weight;
            if (doorCount <= 1)
            {
                // Near-zero early in generation, ramping up to singleDoorRoomWeight only
                // as _normalRoomsSpawned approaches maxRooms.
                weight = singleDoorRoomWeight * deadEndWeightScale;
            }
            else
            {
                // Quadratic bias: 2 doors = 4, 3 doors = 9, 4 doors = 16, etc.
                weight = doorCount * doorCount;
            }

            if (earlyBranchBoost && doorCount >= highBranchDoorThreshold)
            {
                weight *= earlyBranchBoostMultiplier;
            }

            weights[i] = weight;
            totalWeight += weight;
        }

        // Guard against a totalWeight of ~0 (e.g. only single-door prefabs exist and we're
        // very early in generation) - fall back to uniform random among eligible prefabs.
        if (totalWeight <= 0.0001f)
            return eligible[prng.Next(0, eligible.Count)];

        double roll = prng.NextDouble() * totalWeight;
        double cumulative = 0.0;

        for (int i = 0; i < eligible.Count; i++)
        {
            cumulative += weights[i];
            if (roll <= cumulative)
                return eligible[i];
        }

        return eligible[eligible.Count - 1];
    }

    private void AlignRoomToSocket(Transform newRoom, Transform newSocket, Transform targetSocket)
    {
        Quaternion targetRotation = Quaternion.LookRotation(-targetSocket.forward, Vector3.up);
        Quaternion rotationOffset = targetRotation * Quaternion.Inverse(newSocket.rotation);
        newRoom.rotation = rotationOffset * newRoom.rotation;

        Vector3 positionOffset = targetSocket.position - newSocket.position;
        newRoom.position += positionOffset;
    }

    private Collider[] overlapHitBuffer = new Collider[16];

    private bool IsRoomOverlapping(Room candidateRoom)
    {
        if (candidateRoom.boundsColliders == null || candidateRoom.boundsColliders.Count == 0)
        {
            Debug.LogWarning($"[LevelGenerator] Room prefab '{candidateRoom.sourcePrefab?.name ?? candidateRoom.name}' has no boundsColliders assigned. " +
                "Overlap checks cannot detect collisions for this room! Assign at least one trigger BoxCollider in boundsColliders.", candidateRoom);
            return false;
        }

        foreach (BoxCollider box in candidateRoom.boundsColliders)
        {
            Vector3 worldCenter = box.transform.TransformPoint(box.center);
            Vector3 worldHalfExtents = Vector3.Scale(box.size * 0.5f, box.transform.lossyScale);
            Quaternion worldRotation = box.transform.rotation;

            int hitCount = Physics.OverlapBoxNonAlloc(
                worldCenter,
                worldHalfExtents,
                overlapHitBuffer,
                worldRotation,
                roomBoundsLayer,
                QueryTriggerInteraction.Collide
            );

            if (hitCount == overlapHitBuffer.Length)
            {
                overlapHitBuffer = new Collider[overlapHitBuffer.Length * 2];
                hitCount = Physics.OverlapBoxNonAlloc(
                    worldCenter,
                    worldHalfExtents,
                    overlapHitBuffer,
                    worldRotation,
                    roomBoundsLayer,
                    QueryTriggerInteraction.Collide
                );
            }

            for (int i = 0; i < hitCount; i++)
            {
                if (overlapHitBuffer[i].transform.root != candidateRoom.transform.root &&
                    !overlapHitBuffer[i].transform.IsChildOf(candidateRoom.transform))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void CapOpenDoorways()
    {
        if (deadEndWallPrefab == null) return;

        foreach (Transform socket in openSockets)
        {
            Quaternion wallRotation = Quaternion.LookRotation(-socket.forward, Vector3.up);
            Instantiate(deadEndWallPrefab, socket.position, wallRotation, transform);
        }

        openSockets.Clear();
    }

    private void ClearExistingLevel()
    {
        // Only destroys children of LevelGenerator; leaves StartingRoom untouched
        for (int i = transform.childCount - 1; i >= 0; i--)
        {
            DestroyImmediate(transform.GetChild(i).gameObject);
        }

        openSockets.Clear();
        spawnedRooms.Clear();
        socketOwner.Clear();
        deliveryRoomPositions.Clear();
    }
}
