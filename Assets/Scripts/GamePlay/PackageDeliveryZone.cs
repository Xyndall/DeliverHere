using System.Collections.Generic;
using UnityEngine;
using Unity.Netcode;
using DeliverHere.Items;
using DeliverHere.Audio;
using TMPro;

namespace DeliverHere.GamePlay
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Collider))]
    public class PackageDeliveryZone : MonoBehaviour
    {
        [Header("Money")]
        [Tooltip("If true, deposit directly into the bank. If false, add to today's earnings (recommended).")]
        [SerializeField] private bool depositDirectlyToBank = false;

        [Tooltip("MoneyTargetManager used when GameManager.Instance is not available.")]
        [SerializeField] private MoneyTargetManager moneyTargetManager;

        [Header("Filtering")]
        [Tooltip("Only objects on these layers will be considered. Leave default to accept all.")]
        [SerializeField] private LayerMask packageMask = ~0;

        [Tooltip("Optional required tag on incoming object or its parents.")]
        [SerializeField] private string requiredTag = "";

        [Header("Batch Delivery")]
        [Tooltip("Automatically deliver all packages in zone when the timer expires.")]
        [SerializeField] private bool autoDeliverOnTimerEnd = true;

        [Tooltip("Also clear (consume/despawn) packages after batch delivery.")]
        [SerializeField] private bool consumePackageOnDeposit = true;

        [Tooltip("Ignore repeated trigger hits from the same object (safety window).")]
        [SerializeField] private float reEntryIgnoreSeconds = 0.25f;

        [Header("World Text Display")]
        [Tooltip("Optional: World text prefab to spawn and display quota progress.")]
#pragma warning disable CS0414 // Reserved for future use
        [SerializeField] private bool autoCreateWorldText = true;
#pragma warning restore CS0414
        [SerializeField] private Vector3 worldTextOffset = new Vector3(0f, 5f, 0f);

        [Header("Audio")] // NEW: Audio section
        [Tooltip("Play sound when package enters delivery zone")]
        [SerializeField] private bool enableZoneEntrySound = true;

        private Collider _zoneCollider;

        // Tracking packages currently inside the zone (pending delivery)
        private readonly HashSet<PackageProperties> _pendingPackages = new HashSet<PackageProperties>();

        // Guards against double crediting across the batch call.
        private readonly HashSet<ulong> _processedNetworkIds = new HashSet<ulong>();
        private readonly Dictionary<int, float> _processedInstanceIdUntil = new Dictionary<int, float>();

        // For ensuring we only auto-batch once per day.
        private int _lastDeliveredDay = -1;

        // Timer reference (replaces DayNightCycle)
        private GameTimer _timer;

        // NOTE: These were previously NetworkVariable<T>. This component is driven
        // locally on each peer by DailyDeliveryZoneManager (which replicates the
        // *selection*/quota data itself via its own NetworkList<int>), so each peer's
        // PackageDeliveryZone only ever needs to reflect local, server/host-authoritative
        // state computed from already-synced data. No direct network replication of this
        // component's own state is required.
        private int _totalValueInZone;
        private int _individualQuota;
        private bool _quotaMet;
        private bool _isPrimaryZone;

        public int TotalValueInZone => _totalValueInZone;
        public int IndividualQuota => _individualQuota;
        public bool IsQuotaMet => _quotaMet;
        public bool IsPrimaryZone => _isPrimaryZone;

        private void Awake()
        {
            _zoneCollider = GetComponent<Collider>();
            if (_zoneCollider != null && !_zoneCollider.isTrigger)
            {
                Debug.LogWarning("[PackageDeliveryZone] Collider wasn't trigger. Enabling trigger.");
                _zoneCollider.isTrigger = true;
            }

            if (moneyTargetManager == null && GameManager.Instance != null)
            {
                moneyTargetManager = FindFirstObjectByType<MoneyTargetManager>();
            }

            // Push initial value to UI immediately if this is primary
            UpdateGameManagerUI(_totalValueInZone);
        }

        private void OnEnable()
        {
            FindTimerAndSubscribe();
        }

        private void OnDisable()
        {
            UnsubscribeTimer();

            // Reset UI to 0 when this zone is disabled (only if primary)
            if (_isPrimaryZone && GameManager.Instance != null)
            {
                GameManager.Instance.OnDeliveryZoneValueChanged(0, _individualQuota);
            }

            // Clear pending packages when zone is disabled
            _pendingPackages.Clear();

            // Reset local value if we're the processing authority
            if (IsProcessingAuthority())
            {
                _totalValueInZone = 0;
            }
        }

        private void FindTimerAndSubscribe()
        {
            if (!autoDeliverOnTimerEnd) return;
            if (_timer == null)
                _timer = FindFirstObjectByType<GameTimer>();

            if (_timer != null)
                _timer.OnDayTimerAboutToExpire += HandleTimerAboutToExpire;
        }

        private void UnsubscribeTimer()
        {
            if (_timer != null)
                _timer.OnDayTimerAboutToExpire -= HandleTimerAboutToExpire;
        }

        private void HandleTimerAboutToExpire()
        {
            if (!autoDeliverOnTimerEnd) return;

            int currentDay = moneyTargetManager != null ? moneyTargetManager.CurrentDay :
                             (GameManager.Instance != null ? GameManager.Instance.GetCurrentDay() : -1);

            if (currentDay >= 0 && _lastDeliveredDay == currentDay)
                return; // Already delivered this day.

            // 1) Deliver anything currently in the zone.
            DeliverAllPending();

            // 2) Regardless of delivery status, delete all remaining packages in the scene.
            ClearAllScenePackages();

            _lastDeliveredDay = currentDay;
        }

        private void ClearAllScenePackages()
        {
            if (!IsProcessingAuthority()) return;

            var allPackages = FindObjectsByType<PackageProperties>(FindObjectsSortMode.None);
            int cleared = 0;

            for (int i = 0; i < allPackages.Length; i++)
            {
                var p = allPackages[i];
                if (p == null) continue;

                // Skip if already processed and despawned/destroyed
                if (IsAlreadyProcessed(p)) continue;

                // Despawn/destroy the GameObject
                DespawnOrDestroy(p.gameObject);
                cleared++;
            }

            if (cleared > 0)
            {
                Debug.Log($"[PackageDeliveryZone] Cleared {cleared} undelivered package(s) at timer end.");
            }

            // Also clear local tracking sets to avoid stale references
            _pendingPackages.RemoveWhere(p => p == null || IsAlreadyProcessed(p));
            _processedNetworkIds.Clear();
            _processedInstanceIdUntil.Clear();

            // Reset zone value
            if (IsProcessingAuthority())
            {
                SetTotalValueInZone(0);
            }
        }

        // Trigger accumulation only (no immediate delivery)
        private void OnTriggerEnter(Collider other)
        {
            TryRegister(other);
        }

        private void OnTriggerStay(Collider other)
        {
            // Keep trying in case object entered before server authority, etc.
            TryRegister(other);
        }

        private void OnTriggerExit(Collider other)
        {
            TryUnregister(other);
        }

        private void TryRegister(Collider other)
        {
            if (!IsProcessingAuthority()) return;
            if (other == null) return;
            if (!IsLayerAllowed(other.gameObject.layer)) return;
            if (!IsTagAllowed(other.transform)) return;

            var props = other.GetComponentInParent<PackageProperties>();
            if (props == null) return;

            // If already processed (delivered) ignore.
            if (IsAlreadyProcessed(props)) return;

            // Add to pending if not already there
            if (_pendingPackages.Add(props))
            {
                // NEW: Play zone entry sound
                if (enableZoneEntrySound && AudioManager.Instance != null)
                {
                    AudioManager.Instance.PlaySFXByName("packageEnterZone", props.transform.position);
                }

                // Recalculate total value
                RecalculateZoneValue();
            }
        }

        public void ForceDeliverNow()
        {
            DeliverAllPending();
        }

        private void TryUnregister(Collider other)
        {
            if (other == null) return;
            var props = other.GetComponentInParent<PackageProperties>();
            if (props == null) return;

            if (_pendingPackages.Remove(props))
            {
                // Recalculate total value
                RecalculateZoneValue();
            }
        }

        private void RecalculateZoneValue()
        {
            if (!IsProcessingAuthority()) return;

            int total = 0;
            _pendingPackages.RemoveWhere(p => p == null || IsAlreadyProcessed(p));

            foreach (var p in _pendingPackages)
            {
                if (p != null && !IsAlreadyProcessed(p))
                {
                    total += p.Value;
                }
            }

            SetTotalValueInZone(total);

            // Check if quota is met
            if (_individualQuota > 0)
            {
                bool quotaMet = total >= _individualQuota;
                if (quotaMet != _quotaMet)
                {
                    _quotaMet = quotaMet;
                }
            }
        }

        private void SetTotalValueInZone(int value)
        {
            if (_totalValueInZone == value) return;
            int previous = _totalValueInZone;
            _totalValueInZone = value;
            OnTotalValueChanged(previous, value);
        }

        /// <summary>
        /// Called by DailyDeliveryZoneManager to set this zone's individual quota.
        /// </summary>
        public void SetIndividualQuota(int quota)
        {
            if (!IsProcessingAuthority()) return;

            _individualQuota = Mathf.Max(0, quota);
            _quotaMet = false; // Reset quota met status

            Debug.Log($"[PackageDeliveryZone] Quota set to ${quota}");
        }

        /// <summary>
        /// Sets whether this zone is the primary zone reported to the UI.
        /// Called by DailyDeliveryZoneManager.
        /// </summary>
        public void SetPrimaryZone(bool isPrimary)
        {
            if (_isPrimaryZone == isPrimary) return;

            bool previous = _isPrimaryZone;
            _isPrimaryZone = isPrimary;
            OnPrimaryZoneChanged(previous, isPrimary);
        }

        /// <summary>
        /// Resets the zone for a new day (called by DailyDeliveryZoneManager).
        /// </summary>
        public void ResetForNewDay()
        {
            if (!IsProcessingAuthority()) return;

            _totalValueInZone = 0;
            _quotaMet = false;
            _pendingPackages.Clear();
            _processedNetworkIds.Clear();
            _processedInstanceIdUntil.Clear();
            _lastDeliveredDay = -1;

            if (_isPrimaryZone && GameManager.Instance != null)
            {
                GameManager.Instance.OnDeliveryZoneValueChanged(0, _individualQuota);
            }
        }

        private void OnPrimaryZoneChanged(bool previous, bool current)
        {
            // When we become primary, push current value
            if (current && !previous)
            {
                UpdateGameManagerUI(_totalValueInZone);
            }
            // When we lose primary status, reset UI to 0
            else if (!current && previous)
            {
                if (GameManager.Instance != null)
                {
                    GameManager.Instance.OnDeliveryZoneValueChanged(0, _individualQuota);
                }
            }
        }

        private void OnTotalValueChanged(int previous, int current)
        {
            // Only push UI updates if this is the primary zone
            if (_isPrimaryZone)
            {
                UpdateGameManagerUI(current);
            }
        }

        private void UpdateGameManagerUI(int currentValue)
        {
            if (_isPrimaryZone && GameManager.Instance != null)
            {
                GameManager.Instance.OnDeliveryZoneValueChanged(currentValue, _individualQuota);
            }
        }

        private void DeliverAllPending()
        {
            if (!IsProcessingAuthority()) return;

            // Clean up any nulls (destroyed objects)
            var toDeliver = new List<PackageProperties>();
            foreach (var p in _pendingPackages)
            {
                if (p != null) toDeliver.Add(p);
            }

            Debug.Log($"[PackageDeliveryZone] Starting delivery. Pending packages: {_pendingPackages.Count}, Valid packages: {toDeliver.Count}");

            int totalReward = 0;
            int deliveredCount = 0;
            for (int i = 0; i < toDeliver.Count; i++)
            {
                var props = toDeliver[i];
                if (props == null) continue;
                if (IsAlreadyProcessed(props))
                {
                    Debug.LogWarning($"[PackageDeliveryZone] Package {i} already processed, skipping");
                    continue;
                }

                int reward = Mathf.Max(0, props.GetDeliveryReward());
                if (reward <= 0)
                {
                    Debug.LogWarning($"[PackageDeliveryZone] Package {i} has no reward, skipping");
                    continue;
                }

                DepositReward(reward);
                MarkProcessed(props);
                totalReward += reward;
                deliveredCount++;

                Debug.Log($"[PackageDeliveryZone] Delivered package {deliveredCount}: ${reward}");

                if (consumePackageOnDeposit)
                {
                    DespawnOrDestroy(props.gameObject);
                }
            }

            if (deliveredCount > 0)
            {
                Debug.Log($"[PackageDeliveryZone] Batch delivered {deliveredCount} packages for total ${totalReward}.");

                // CHANGED: Register all packages at once instead of one by one
                if (GameManager.Instance != null)
                {
                    GameManager.Instance.RegisterPackagesDelivered(deliveredCount);
                }
                else
                {
                    Debug.LogWarning($"[PackageDeliveryZone] GameManager.Instance is null, {deliveredCount} packages not registered!");
                }
            }
            else
            {
                Debug.LogWarning($"[PackageDeliveryZone] No packages were delivered. Pending: {_pendingPackages.Count}, ToDeliver: {toDeliver.Count}");
            }

            // Remove consumed/destroyed from pending
            _pendingPackages.RemoveWhere(p => p == null || IsAlreadyProcessed(p));

            // Reset zone value after delivery
            if (IsProcessingAuthority())
            {
                SetTotalValueInZone(0);
            }
        }

        private void DepositReward(int reward)
        {
            if (!depositDirectlyToBank)
            {
                if (GameManager.Instance != null)
                {
                    GameManager.Instance.AddMoney(reward);
                }
                else if (moneyTargetManager != null)
                {
                    moneyTargetManager.AddMoney(reward);
                }
            }
            else
            {
                var mgr = moneyTargetManager != null ? moneyTargetManager
                         : (GameManager.Instance != null ? FindFirstObjectByType<MoneyTargetManager>() : null);

                if (mgr != null)
                {
                    int newBank = mgr.BankedMoney + reward;
                    mgr.SetBankedMoney(newBank);
                }
                else if (GameManager.Instance != null)
                {
                    GameManager.Instance.AddMoney(reward);
                }
            }
        }

        /// <summary>
        /// True if this peer is responsible for authoritative delivery processing
        /// (server/host in multiplayer, or always true in standalone/offline play).
        /// </summary>
        private bool IsProcessingAuthority()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null) return true;
            return nm.IsServer;
        }

        private bool IsLayerAllowed(int layer) => (packageMask.value & (1 << layer)) != 0;

        private bool IsTagAllowed(Transform t)
        {
            if (string.IsNullOrEmpty(requiredTag)) return true;
            var cur = t;
            while (cur != null)
            {
                if (cur.CompareTag(requiredTag)) return true;
                cur = cur.parent;
            }
            return false;
        }

        private bool IsAlreadyProcessed(PackageProperties props)
        {
            var no = props.GetComponent<NetworkObject>();
            if (no != null && no.IsSpawned)
            {
                return _processedNetworkIds.Contains(no.NetworkObjectId);
            }

            int id = props.gameObject.GetInstanceID();
            if (_processedInstanceIdUntil.TryGetValue(id, out float until))
            {
                if (Time.time <= until) return true;
            }
            return false;
        }

        private void MarkProcessed(PackageProperties props)
        {
            var no = props.GetComponent<NetworkObject>();
            if (no != null && no.IsSpawned)
            {
                _processedNetworkIds.Add(no.NetworkObjectId);
            }
            else
            {
                int id = props.gameObject.GetInstanceID();
                _processedInstanceIdUntil[id] = Time.time + Mathf.Max(0f, reEntryIgnoreSeconds);
            }
        }

        private void DespawnOrDestroy(GameObject go)
        {
            var no = go.GetComponent<NetworkObject>();
            if (no != null)
            {
                PackagePool.Release(no);
            }
            else
            {
                Destroy(go);
            }
        }

        // Inspector context menu actions (no UI needed)
        [ContextMenu("Debug/Deliver Now (This Zone)")]
        private void Debug_DeliverNow_ThisZone()
        {
            bool serverOrStandalone = NetworkManager.Singleton == null || NetworkManager.Singleton.IsServer;
            if (!serverOrStandalone)
            {
                Debug.LogWarning("[PackageDeliveryZone] Deliver Now can only be triggered by server/host.");
                return;
            }
            ForceDeliverNow();
        }

        [ContextMenu("Debug/Deliver Now (All Zones)")]
        private void Debug_DeliverNow_AllZones()
        {
            bool serverOrStandalone = NetworkManager.Singleton == null || NetworkManager.Singleton.IsServer;
            if (!serverOrStandalone)
            {
                Debug.LogWarning("[PackageDeliveryZone] Deliver Now (All Zones) can only be triggered by server/host.");
                return;
            }
            var zones = FindObjectsByType<PackageDeliveryZone>(FindObjectsSortMode.None);
            int triggered = 0;
            foreach (var z in zones)
            {
                if (z != null && z.isActiveAndEnabled)
                {
                    z.ForceDeliverNow();
                    triggered++;
                }
            }
            Debug.Log($"[PackageDeliveryZone] Deliver Now invoked across {triggered} delivery zone(s).");
        }

#if UNITY_EDITOR
        private void OnValidate()
        {
            if (_zoneCollider == null) _zoneCollider = GetComponent<Collider>();
            if (_zoneCollider != null && !_zoneCollider.isTrigger)
                _zoneCollider.isTrigger = true;
        }

        private void OnDrawGizmosSelected()
        {
            if (_zoneCollider == null) _zoneCollider = GetComponent<Collider>();
            if (_zoneCollider == null) return;

            // Draw in special color if primary zone
            Gizmos.color = _isPrimaryZone
                ? new Color(1f, 0.5f, 0f, 0.45f)  // Orange for primary
                : new Color(0.2f, 1f, 0.2f, 0.35f); // Green for normal

            var box = _zoneCollider as BoxCollider;
            var sphere = _zoneCollider as SphereCollider;
            var capsule = _zoneCollider as CapsuleCollider;

            if (box != null)
            {
                Gizmos.matrix = box.transform.localToWorldMatrix;
                Gizmos.DrawCube(box.center, box.size);
                Gizmos.matrix = Matrix4x4.identity;
            }
            else if (sphere != null)
            {
                Gizmos.DrawSphere(sphere.bounds.center, sphere.radius * Mathf.Max(
                    sphere.transform.lossyScale.x,
                    Mathf.Max(sphere.transform.lossyScale.y, sphere.transform.lossyScale.z)));
            }
            else if (capsule != null)
            {
                Gizmos.DrawSphere(capsule.bounds.center, Mathf.Max(capsule.radius, 0.1f));
            }
        }
#endif
    }
}

