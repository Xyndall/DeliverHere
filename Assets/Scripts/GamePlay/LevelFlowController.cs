using DeliverHere.GamePlay;
using System.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

public partial class LevelFlowController : MonoBehaviour
{
    [Tooltip("Seconds to wait for level load before timing out.")]
    [SerializeField] private float loadTimeoutSeconds = 10f;

    // NEW: how long to keep showing loading AFTER teleport (lets transforms settle)
    [Tooltip("Extra seconds to wait after teleporting players before starting gameplay.")]
    [SerializeField] private float postTeleportStartDelaySeconds = 0.25f;

    [SerializeField] private LevelLoader levelLoader;
    
    // NEW: Loading screen reference
    [Header("UI References")]
    [SerializeField] private LoadingScreen loadingScreen;
    [SerializeField] private bool autoFindLoadingScreen = true;

    private bool IsServer => NetworkManager.Singleton == null || NetworkManager.Singleton.IsServer;

    private void OnEnable()
    {
        // Clients report their local scene loads to server
        SceneManager.sceneLoaded += ClientSceneLoadedHandler;
    }

    private void OnDisable()
    {
        SceneManager.sceneLoaded -= ClientSceneLoadedHandler;
        if (levelLoader != null)
        {
            levelLoader.OnLevelUnloaded -= OnLevelUnloaded_Server;
        }
    }

    private void Awake()
    {
        if (levelLoader == null)
            levelLoader = LevelLoader.Instance ?? FindFirstObjectByType<LevelLoader>();

        if (loadingScreen == null && autoFindLoadingScreen)
            loadingScreen = FindFirstObjectByType<LoadingScreen>();
    }

    // Public entry point you can call from UI, NetworkGameState, etc.
    public void StartLoadNextLevel()
    {
        if (NetworkManager.Singleton != null && !NetworkManager.Singleton.IsServer)
        {
            Debug.LogWarning("[LevelFlowController] StartLoadNextLevel must be called on the server/host.");
            return;
        }
        StartCoroutine(LoadNextAndThenStartCoroutine());
    }

    private IEnumerator LoadNextAndThenStartCoroutine()
    {
        if (levelLoader == null)
        {
            Debug.LogError("[LevelFlowController] levelLoader is null. Assign in inspector or via LevelLoader.Instance.");
            yield break;
        }

        bool serverLoaded = false;
        void OnLoaded(string sceneName)
        {
            Debug.Log($"[LevelFlowController] OnLevelLoaded received on server for '{sceneName}'.");
            serverLoaded = true;
        }

        levelLoader.OnLevelLoaded += OnLoaded;
        Debug.Log("[LevelFlowController] Requesting next level load on server...");
        levelLoader.LoadNextLevel();

        float deadline = Time.time + loadTimeoutSeconds;
        while (!serverLoaded && Time.time < deadline)
            yield return null;

        levelLoader.OnLevelLoaded -= OnLoaded;

        if (!serverLoaded)
            Debug.LogWarning("[LevelFlowController] Server scene load timed out or didn't match expected name.");

        // NEW: wait for the server's own LevelGenerator to finish building rooms
        // before we start handshaking with clients / positioning players.
        yield return WaitForLevelGeneration_Coroutine();

        // Optional small wait to allow a frame for spawned objects / NetworkObjects to settle
        yield return null;

        // Server/host: wait for clients to be ready, THEN position players, THEN start gameplay.
        if (NetworkManager.Singleton == null || NetworkManager.Singleton.IsServer)
        {
            var netState = NetworkGameState.Instance ?? FindFirstObjectByType<NetworkGameState>();
            if (netState != null)
            {
                netState.BeginClientReadyHandshake(() =>
                {
                    Debug.Log("[LevelFlowController] All clients ready (or timeout) — positioning players...");

                    // Ensure timer doesn't tick while we teleport/settle.
                    GameManager.Instance?.SetGameplayActive(false);

                    // Teleport players to spawn points in the newly loaded level.
                    GameManager.Instance?.PositionPlayersToSpawnPoints();

                    // Finish loading after a short delay (or at least a frame)
                    StartCoroutine(FinishLoadingAndStartGame_Coroutine());
                }, loadTimeoutSeconds);
            }
            else
            {
                // No net state: still position first, then start.
                GameManager.Instance?.SetGameplayActive(false);
                GameManager.Instance?.PositionPlayersToSpawnPoints();
                StartCoroutine(FinishLoadingAndStartGame_Coroutine());
            }
        }
    }

    /// <summary>
    /// Waits (with timeout) for the LevelGenerator present in the currently loaded level
    /// to finish its local generation pass. Safe to call on both server and client.
    /// </summary>
    private IEnumerator WaitForLevelGeneration_Coroutine()
    {
        float deadline = Time.time + loadTimeoutSeconds;

        LevelGenerator generator = LevelGenerator.Instance ?? FindFirstObjectByType<LevelGenerator>();
        while (generator == null && Time.time < deadline)
        {
            yield return null;
            generator = LevelGenerator.Instance ?? FindFirstObjectByType<LevelGenerator>();
        }

        if (generator == null)
        {
            Debug.LogWarning("[LevelFlowController] No LevelGenerator found in loaded level; skipping generation wait.");
            yield break;
        }

        while (!generator.IsGenerationComplete && Time.time < deadline)
            yield return null;

        if (!generator.IsGenerationComplete)
            Debug.LogWarning("[LevelFlowController] Timed out waiting for LevelGenerator to finish generating the level.");
        else
            Debug.Log("[LevelFlowController] LevelGenerator finished generating the level.");
    }

    private IEnumerator FinishLoadingAndStartGame_Coroutine()
    {
        yield return new WaitForSeconds(postTeleportStartDelaySeconds);

        // Hide loading screen if available
        if (loadingScreen != null)
            loadingScreen.gameObject.SetActive(false);

        // Setup level and transition to ReadyToStart state
        OnLevelFullyLoaded_Server();
    }

    private void OnLevelFullyLoaded_Server()
    {
        if (!IsServer) return;

        // Find and setup the delivery zone manager (discover zones, find warehouse)
        var zoneManager = FindFirstObjectByType<DailyDeliveryZoneManager>();
        if (zoneManager != null)
        {
            zoneManager.ServerSetupAfterLevelLoad();
        }

        // Position players at spawn points but DON'T start the game yet
        if (GameManager.Instance != null)
        {
            GameManager.Instance.PositionPlayersToSpawnPoints();
        }

        // FIXED: Set game state to ReadyToStart so the start game button UI shows
        var netState = NetworkGameState.Instance ?? FindFirstObjectByType<NetworkGameState>();
        if (netState != null)
        {
            netState.ServerTransitionToReadyToStart();
        }

        Debug.Log("[LevelFlowController] Level loaded and setup complete. Showing ReadyToStart UI...");
    }

    /// <summary>
    /// Server/host: on lose, unload current level and return players to hub spawn.
    /// </summary>
    public void ReturnPlayersToHub()
    {
        if (NetworkManager.Singleton != null && !NetworkManager.Singleton.IsServer)
        {
            Debug.LogWarning("[LevelFlowController] ReturnPlayersToHub must be called on the server/host.");
            return;
        }

        if (levelLoader == null)
        {
            levelLoader = LevelLoader.Instance ?? FindFirstObjectByType<LevelLoader>();
        }
        if (levelLoader == null)
        {
            Debug.LogError("[LevelFlowController] No LevelLoader available to unload current level.");
            // Still try to reposition players so they don't get stuck
            GameManager.Instance?.StartCoroutine(ServerRepositionPlayersNextFrame());
            return;
        }

        levelLoader.OnLevelUnloaded -= OnLevelUnloaded_Server; // ensure single subscription
        levelLoader.OnLevelUnloaded += OnLevelUnloaded_Server;

        Debug.Log("[LevelFlowController] Unloading current level and returning players to hub...");
        levelLoader.UnloadCurrentLevel();
    }

    private void OnLevelUnloaded_Server(string sceneName)
    {
        levelLoader.OnLevelUnloaded -= OnLevelUnloaded_Server;

        // Optional small wait
        GameManager.Instance?.StartCoroutine(ServerRepositionPlayersNextFrame());
    }

    private IEnumerator ServerRepositionPlayersNextFrame()
    {
        // Allow one frame for objects to settle after unload
        yield return null;

        var netState = NetworkGameState.Instance ?? FindFirstObjectByType<NetworkGameState>();
        if (netState != null)
        {
            // Begin a short handshake so clients are ready before teleport
            netState.BeginClientReadyHandshake(() =>
            {
                GameManager.Instance?.PositionPlayersToSpawnPoints();
                GameManager.Instance?.SetGameplayActive(false);
                Debug.Log("[LevelFlowController] Players returned to hub spawn. Gameplay inactive.");
            }, 3f);
        }
        else
        {
            GameManager.Instance?.PositionPlayersToSpawnPoints();
            GameManager.Instance?.SetGameplayActive(false);
            Debug.Log("[LevelFlowController] Players returned to hub spawn. Gameplay inactive.");
        }
    }

    // CLIENT: when any scene finishes loading locally, notify server that this client is ready.
    private void ClientSceneLoadedHandler(Scene scene, LoadSceneMode mode)
    {
        if (NetworkManager.Singleton == null) return;

        // Server doesn't report to itself
        if (NetworkManager.Singleton.IsServer) return;

        // Only react to the actual level scene load, not unrelated scenes
        // (e.g. bootstrap/connection/persistent scenes) that also fire sceneLoaded.
        if (levelLoader == null)
        {
            levelLoader = LevelLoader.Instance ?? FindFirstObjectByType<LevelLoader>();
        }

        if (levelLoader == null || !string.Equals(scene.name, levelLoader.CurrentLevelName, System.StringComparison.Ordinal))
        {
            return;
        }

        // Defer the RPC until NGO is actually listening (client started and transport ready).
        StartCoroutine(NotifyServerSceneLoadedWhenReady_Coroutine());
    }

    private IEnumerator NotifyServerSceneLoadedWhenReady_Coroutine()
    {
        const float timeoutSeconds = 10f;
        float deadline = Time.realtimeSinceStartup + timeoutSeconds;

        while (Time.realtimeSinceStartup < deadline)
        {
            var nm = NetworkManager.Singleton;
            if (nm != null && nm.IsClient && nm.IsListening)
            {
                var state = NetworkGameState.Instance ?? FindFirstObjectByType<NetworkGameState>();
                if (state != null && state.IsSpawned)
                {
                    // NEW: don't report "ready" until this client's own LevelGenerator
                    // has finished building rooms from the replicated seed.
                    yield return WaitForLevelGeneration_Coroutine();

                    state.ClientSceneLoadedServerRpc();
                    yield break;
                }
            }

            yield return null; // wait a frame and retry
        }

        Debug.LogWarning("[LevelFlowController] Timed out waiting for NetworkManager to listen; did not send ClientSceneLoadedServerRpc.");
    }
}