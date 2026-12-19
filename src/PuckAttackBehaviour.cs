using System.Collections;
using System.Collections.Generic;
using MyPuckMod.Net;
using Unity.Collections;
using UnityEngine;
using UnityEngine.InputSystem;

namespace MyPuckMod
{
    /// <summary>
    /// Main mod controller — split across several partial files for clarity:
    ///   PuckAttackBehaviour.cs           — fields, lifecycle, init helpers
    ///   PuckAttackBehaviour.Bundle.cs    — asset bundle loading
    ///   PuckAttackBehaviour.Commands.cs  — chat command handler
    ///   PuckAttackBehaviour.Spawning.cs  — puck/target/preset spawning helpers
    ///   PuckAttackBehaviour.OpenWorld.cs — server/client open-world spawn + return
    /// </summary>
    public partial class PuckAttackBehaviour : MonoBehaviour
    {
        // ── Asset bundle prefabs ───────────────────────────────────────
        AssetBundle bundle;
        GameObject zigzagPrefab;
        GameObject gridReferencePrefab;
        GameObject preset1Prefab;
        GameObject preset1CPrefab;
        GameObject targetPrefab;
        GameObject cgatePrefab;
        GameObject ncgatePrefab;
        GameObject platformPrefab;
        GameObject platformNCPrefab;
        GameObject platformsPrefab;
        GameObject platformTPrefab;
        // League Races 2-4 routes (assets/openworld/league races/race N.prefab).
        GameObject leagueRace2Prefab;
        GameObject leagueRace3Prefab;
        GameObject leagueRace4Prefab;
        GameObject theatreVideoScreenPrefab;
        // Standalone "WorkingSpeakers" prefab — the artist authors one or
        // more speaker GameObjects under a single root and places it inside
        // the minigames area in Unity.  Spawned client-side preserving the
        // authored transform; WorkingSpeakers.AttachAll then walks the spawn
        // (plus the rest of the open world) and turns every speaker into a
        // quiet 3D-spatial re-emitter of the theatre's video audio.
        GameObject workingSpeakersPrefab;
        // Dartboard minigame.  Used to live inside the platform prefab so it
        // spawned automatically with the rest of the world geometry; asset
        // dev split it out (May 2026) so we load and instantiate it
        // separately on top of the platform spawn.  Server side carries the
        // colliders + DartBoardSticker (sticks pucks on contact); client
        // side is render-only.
        GameObject dartBoardPrefab;

        // Tracked server-side dartboard instance.  Set when
        // SpawnOpenWorldServerSide instantiates the prefab; cleared in
        // TeardownOpenWorldInstance.  Used by DartsDuel to compute a
        // throwing spot for the auto-teleport on accept.  Static
        // because DartsDuel is a static manager and needs to find the
        // dartboard without going through the singleton (avoids a
        // tighter coupling than necessary).
        public static GameObject DartBoardServerObj;

        // Time-trial course pieces — three trigger prefabs the artist
        // ships in the bundle.  QueueArea = start line, CheckPoint =
        // mandatory mid-course gate, FinishLine = end gate.  Spawned
        // server-side as triggers with TimeTrialTrigger components
        // routing OnTriggerEnter to TimeTrial.* state-machine hooks.
        // Always present once the open world is up; only "active"
        // (i.e. mutate state) while TimeTrial.IsActive.
        GameObject queueAreaPrefab;
        GameObject checkPointPrefab;
        GameObject finishLinePrefab;
        public static GameObject QueueAreaServerObj;
        public static GameObject CheckPointServerObj;
        public static GameObject FinishLineServerObj;

        // Per-activity queue-area volumes — authored as trigger prefabs
        // in the bundle (under "queue areas/").  Standing inside one of
        // these client-side surfaces a host/join/launch UI prompt for
        // the corresponding activity.  Spawned client-side only; the
        // server has nothing to do with them (presence is detected
        // locally by the UI via bounds checks).
        GameObject dartsQueueAreaPrefab;
        GameObject skeeballQueueAreaPrefab;
        GameObject curlingQueueAreaPrefab;

        // Optional "Lights.prefab" from the bundle — when present,
        // ApplyOpenWorldClientSide instantiates it instead of running
        // SpawnSunLight, so the user can author lighting in Unity
        // (Directional / Point / Spot / lightmaps / probes) and iterate
        // without touching code.  Absent ⇒ fall back to the hardcoded
        // warm directional sun.
        GameObject lightsPrefab;

        // Street-lamp prefabs.  Each is a container whose direct children are
        // the individual lamp objects placed around the course; StreetLights
        // spawns a warm point light above every one and shows the night set
        // after dusk / the day set after dawn (see StreetLights + DayNightCycle).
        GameObject streetLightsNightPrefab; // "StreetLightsNight" — lit night set
        GameObject streetLightsDayPrefab;   // "StreetLightDay"    — daytime set

        // "NightSkybox" material (assets/openworld/matirials/hdri/
        // nightskybox.mat) — a Skybox/Panoramic wrapping an equirect star photo.
        // Not installed as the skybox; SpawnSunLight pulls a star texture and
        // DayNightCycle overlays it as an additive night-only dome (see
        // StarDome).  Null ⇒ no stars, procedural sky unchanged.
        Material nightSkyboxMaterial;
        // The raw equirect star EXR (assets/openworld/matirials/hdri/
        // deep-dark-space-with-stars_2k…​.exr) — the HDR source the material
        // wraps.  Preferred over the material's _MainTex for the star dome so we
        // use the full-quality texture directly; falls back to _MainTex if absent.
        Texture nightSkyTexture;

        // AreaIndicators prefab — root whose direct children are named
        // per-area trigger volumes (CaveAI, DownstreamAI, TimeTrialAI, …).
        // Spawned client-side only; each child is registered with
        // AreaRegistry, which ActivityHud polls to drive the idle-state
        // location label.  Renderers are stripped on spawn — the volumes
        // are pure Bounds.Contains math.
        GameObject areaIndicatorsPrefab;

        // ── Open world tracking ────────────────────────────────────────
        private GameObject sunLightObject;
        // Spawned client-side instance of lightsPrefab (when present).
        // Mirrors sunLightObject's lifecycle — cleaned up in
        // ApplyReturnClientSide / CleanupLocalOpenWorldVisuals.
        private GameObject lightsObject;
        // "ModStreetLights" root holding the StreetLights driver + both lamp
        // sets.  Tracked separately (not in openWorldClientObjects) so it's
        // torn down explicitly alongside sunLightObject / lightsObject.
        private GameObject streetLightsObject;
        // Spawned game objects we own and clean up.  We split these so that
        // /co (clear) doesn't accidentally tear down the open world for
        // remote players still standing in it.
        //
        //   spawnedObjects        — server-side prop instances (have physics).
        //   clientPropObjects     — visual-only prop instances spawned on pure
        //                           clients from CMM PropSpawn broadcasts.
        //   openWorldServerObjects / openWorldClientObjects — the level platform
        //                           halves.
        public static List<GameObject> spawnedObjects = new List<GameObject>();
        public static List<GameObject> clientPropObjects = new List<GameObject>();
        public static List<GameObject> openWorldServerObjects = new List<GameObject>();
        public static List<GameObject> openWorldClientObjects = new List<GameObject>();

        // Per-prop network id used by CMM PropSpawn/PropMove so client visuals
        // can be located by id when the server-side instance teleports.  Server
        // increments at each spawn.  Cleared by /clearobjects on both sides.
        public static ushort _nextPropId = 1;
        public static readonly Dictionary<ushort, GameObject> clientPropById = new Dictionary<ushort, GameObject>();

        // Static accessor so the CMM PropSpawn handler can resolve prefabs
        // without having to walk the scene graph.  The controller is a
        // singleton-by-construction in Mod.cs.
        public static PuckAttackBehaviour Instance { get; private set; }

        // True once /openworld has been processed in this session.  We keep
        // the world persistent so multiple players can use it concurrently.
        private static bool _openWorldSpawnedServer;
        private static bool _openWorldSpawnedClient;

        // ── Player + puck refs ─────────────────────────────────────────
        private Rigidbody puckBody;
        private Rigidbody playerBody;
        private bool scrollChatNextFrame = false;
        private bool initialized;
        private bool clampEnabled = true;

        // Spawn point handling moved to PerPlayerConfigManager (per-client, server-authoritative).

        // Captured the very first spawn — used by /rinkreturn and /spawnpoint.
        Vector3 originalSpawnPosition;
        Quaternion originalSpawnRotation;
        bool hasCapturedOriginalSpawn = false;

        // Per-player target ownership.  One MovingTarget per clientId.
        // Spawning a new target for a player despawns their previous one;
        // disconnect cleans up via OnPlayerRemoved.  Server-only state.
        internal readonly System.Collections.Generic.Dictionary<ulong, MovingTarget> _targetsByPlayer
            = new System.Collections.Generic.Dictionary<ulong, MovingTarget>();

        // One-shot welcome message state.  Fires on the transition into
        // ModPresence.Active (i.e. join), not on warmup detection — so each
        // player sees it exactly once per session join, regardless of puck
        // count or warmup state.  Resets on Deactivate (disconnect) so a
        // reconnect re-shows it.
        //
        // Debounced: a momentary blip (Active flickers off→on inside a few
        // seconds) used to retrigger the welcome popup on every flip.
        // _modPresenceLastFlipAt gates the reset so flips inside the cooldown
        // window are ignored — real disconnect/reconnect cycles take far
        // longer than this and still re-show normally.
        private bool _modPresenceWasActive;
        private bool _welcomeShown;
        private float _modPresenceLastFlipAt = float.NegativeInfinity;
        private const float WELCOME_REARM_COOLDOWN_SEC = 5f;

        // Event manager listeners
        private System.Action<SceneLoaded> onSceneLoadedAction;
        private System.Action<ChatCommandReceived> onChatCommandAction;

        // ── Lifecycle ──────────────────────────────────────────────────

        void Awake()
        {
            Debug.Log("PuckAttackBehaviour started");
            Instance = this;
            LoadBundle();

            // NetworkBoundsPatch used to be installed here unconditionally.
            // It's now installed by ModPresence.Activate(), so vanilla servers
            // never see our transpiler in SynchronizedObjectManager.
        }

        void OnEnable()
        {
            onSceneLoadedAction = OnSceneLoaded;
            EventManager.Subscribe(onSceneLoadedAction);

            onChatCommandAction = OnChatCommand;
            EventManager.Subscribe(onChatCommandAction);
        }

        void OnDisable()
        {
            if (onSceneLoadedAction != null)
            {
                EventManager.Unsubscribe(onSceneLoadedAction);
                onSceneLoadedAction = null;
            }

            if (onChatCommandAction != null)
            {
                EventManager.Unsubscribe(onChatCommandAction);
                onChatCommandAction = null;
            }

            // Drop ClaimChanged subscribers so dead handlers from a previous
            // mod-enable cycle don't accumulate across disable/re-enable.
            TheatreVideoScreen.ResetSubscribers();
        }

        void Start()
        {
            // Re-enabling the mod mid-session lands here without an
            // OnSceneLoaded trigger.  If we're already in level_default, kick
            // off the auto-spawn ourselves so the open world reappears
            // without the user having to scene-cycle.
            var activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (activeScene.IsValid() && activeScene.name == "level_default")
            {
                StartCoroutine(AutoSpawnOpenWorld());
            }
        }

        void OnApplicationQuit()
        {
            if (playerBody != null && hasCapturedOriginalSpawn)
            {
                clampEnabled = true;
                ReturnToSpawn();
                Debug.Log("/rinkreturn executed automatically on quit/disconnect");
            }
        }

        // ── Scene management ───────────────────────────────────────────

        private void OnSceneLoaded(SceneLoaded message)
        {
            UnityEngine.SceneManagement.Scene scene = message.Scene;

            // Locker room scene → reset clamp + restore scoreboard.
            if (scene.buildIndex == 1)
            {
                RemoveSunlight();
                clampEnabled = true;

                Scoreboard scoreboard = Object.FindFirstObjectByType<Scoreboard>();
                if (scoreboard != null)
                {
                    GameApi.SetScoreboardVisible(scoreboard, true);
                    Debug.Log("Scoreboard turned back on");
                }
            }

            // Every scene transition destroys the GameObjects we spawned, so
            // the spawn-guard flags become stale.  Reset them so the next
            // level_default load can repopulate the world from scratch.
            ResetOpenWorldSpawnState();
            Net.OpenWorldNetworkSync.ServerOpenWorldActive = false;
            hasCapturedOriginalSpawn = false;

            // Re-hide minimap on every scene transition: a fresh UIMinimap is
            // initialized per-scene, so the "intent=hidden" flag has to be
            // re-applied or the new instance shows up.  Skipped when the mod
            // is inert so vanilla servers see vanilla UI.
            if (Net.ModPresence.Active)
                Net.MinimapToggle.Reapply();

            // Gameplay scene → auto-spawn the open world.  No more /openworld
            // chat command; the level IS the open world.  AutoSpawnOpenWorld
            // gates itself to NetworkRoles.IsServer, so pure clients here
            // just wait for the server's CMM Enter and don't do anything.
            if (scene.name == "level_default")
            {
                StartCoroutine(AutoSpawnOpenWorld());
            }
        }

        private static void ResetOpenWorldSpawnState()
        {
            _openWorldSpawnedServer = false;
            _openWorldSpawnedClient = false;
            openWorldServerObjects.Clear();
            openWorldClientObjects.Clear();
            // Tracked rink renderers/colliders belong to the unloaded scene —
            // forget them so the next level_default load walks fresh.
            Net.ArenaHider.RestoreAll();
        }

        private void RemoveSunlight()
        {
            if (sunLightObject != null)
            {
                Destroy(sunLightObject);
                sunLightObject = null;
                Debug.Log("Sunlight removed for Changing Room scene");
            }
        }

        private void OnSceneUnloaded(UnityEngine.SceneManagement.Scene scene)
        {
            if (playerBody != null && hasCapturedOriginalSpawn)
            {
                clampEnabled = true;
                ReturnToSpawn();
                Debug.Log("/rinkreturn executed automatically on scene unload: " + scene.name);
            }
        }

        // ── Player / puck initialisation ───────────────────────────────

        void InitializeIfNeeded()
        {
            if (puckBody == null || playerBody == null)
                initialized = false;

            if (initialized)
                return;

            Rigidbody[] bodies = Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None);

            foreach (Rigidbody rb in bodies)
            {
                string name = rb.gameObject.name.ToLower();

                if (name.Contains("puck"))
                    puckBody = rb;

                if (name.Contains("player") && !name.Contains("goalie"))
                    playerBody = rb;
            }

            if (puckBody != null && playerBody != null)
                initialized = true;

            if (puckBody != null)
            {
                Collider puckCollider = puckBody.GetComponent<Collider>();
                if (puckCollider != null && puckCollider.material == null)
                {
                    PhysicsMaterial puckMat = new PhysicsMaterial();
                    puckMat.bounciness = 1f;
                    puckMat.bounceCombine = PhysicsMaterialCombine.Maximum;
                    puckMat.dynamicFriction = 0f;
                    puckMat.staticFriction = 0f;
                    puckMat.frictionCombine = PhysicsMaterialCombine.Minimum;
                    puckCollider.material = puckMat;
                }
            }
        }

        bool IsWarmupByPuckCount()
        {
            Rigidbody[] bodies = Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None);
            int puckCount = 0;
            foreach (Rigidbody rb in bodies)
                if (rb.gameObject.name.ToLower().Contains("puck"))
                    puckCount++;
            return puckCount > 1;
        }

        bool IsAtLeastOnePuck()
        {
            Rigidbody[] bodies = Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None);
            int puckCount = 0;
            foreach (Rigidbody rb in bodies)
                if (rb.gameObject.name.ToLower().Contains("puck"))
                    puckCount++;
            return puckCount >= 1;
        }

        Vector3 ClampToRink(Vector3 pos)
        {
            if (!clampEnabled)
                return pos;

            float minX = -25f;
            float maxX = 25f;
            float minZ = -50f;
            float maxZ = 50f;

            pos.x = Mathf.Clamp(pos.x, minX, maxX);
            pos.z = Mathf.Clamp(pos.z, minZ, maxZ);

            return pos;
        }

        // ── Update loop (input + cross-network sync poll) ──────────────

        // Throttle for the defensive minimap re-hide.  The Harmony patch on
        // UIMinimap.Show + the OnSceneLoaded reapply already cover the common
        // paths, but the main-menu scene still managed to leave the minimap
        // visible in one report.  This periodic re-apply is the belt and
        // suspenders that costs nothing.
        private float _nextMinimapCheck;

        // Next wall-clock at which TickSpectatorChecks will scan participants.
        // Throttled to ~2 Hz — team / spectator changes don't need
        // every-frame response, and the check iterates every connected
        // client * each activity-disconnect handler.
        private float _nextSpectatorCheckAbs;

        /// <summary>
        /// True when a client should be treated as if they had disconnected
        /// for activity-participation purposes:
        ///   • Player is gone (null)
        ///   • Team is None (un-assigned / switched to spectator team)
        ///   • Spectator camera is spawned (actively flying spectator)
        ///   • No PlayerBody (between PositionSelect and Play)
        /// Mirrors the conditions <see cref="UI.ActivityHud.IsLocalSpectator"/>
        /// uses for the HUD label, so a player who shows blank on their own
        /// HUD is also treated as out-of-game by every activity controller.
        /// </summary>
        public static bool IsPlayerEffectivelyDisconnected(ulong clientId)
        {
            try
            {
                var pm = GameApi.Players;
                if (pm == null) return false;   // can't resolve — don't kick on a transient lookup miss
                var p = pm.GetPlayerByClientId(clientId);
                if (p == null) return true;
                if (p.Team == PlayerTeam.None) return true;
                if (p.IsSpectatorCameraSpawned) return true;
                if (p.PlayerBody == null) return true;
                return false;
            }
            catch { return false; }
        }

        // Iterate every connected client and forward any that have become
        // spectator-equivalent to each activity / lobby disconnect handler.
        // The handlers are idempotent (each early-returns when the client
        // isn't a participant), so calling them on already-removed entries
        // costs only a dictionary lookup.  Throttled because team/spectator
        // changes are user-driven (menu pick), not per-frame.
        private void TickSpectatorChecks()
        {
            if (!Net.NetworkRoles.IsServer) return;
            float now = Time.unscaledTime;
            if (now < _nextSpectatorCheckAbs) return;
            _nextSpectatorCheckAbs = now + 0.5f;

            var nm = Unity.Netcode.NetworkManager.Singleton;
            if (nm == null) return;
            var clients = nm.ConnectedClientsIds;
            if (clients == null) return;

            for (int i = 0; i < clients.Count; i++)
            {
                ulong cid = clients[i];
                if (!IsPlayerEffectivelyDisconnected(cid)) continue;

                try { DartsDuel.OnClientDisconnect(cid); } catch { }
                try { SkeeballDuel.OnClientDisconnect(cid); } catch { }
                try { TimeTrial.OnClientDisconnect(cid); } catch { }
                try { CurlingDuel.OnClientDisconnect(cid); } catch { }
                try { ParkourMinigame.OnClientDisconnect(cid); } catch { }
                try { PuckOff.OnClientDisconnect(cid); } catch { }
                try { MyPuckMod.Lobby.ActivityLobby.OnClientDisconnect(cid); } catch { }
            }
        }

        // Scratch set reused each frame to collect the active throwers
        // for TurnImmunity without per-frame allocation.
        private readonly System.Collections.Generic.HashSet<ulong> _turnImmunityScratch
            = new System.Collections.Generic.HashSet<ulong>();

        void Update()
        {
            // CMM may not be available until NetworkManager is up — keep
            // re-trying registration each frame until it succeeds.
            OpenWorldNetworkSync.EnsureRegistered();

            // Time trial state machine tick — checks the 5-min DNF
            // timer, lost-puck per-participant, and broadcasts the HUD
            // at HudBroadcastInterval cadence.  Server-only; no-op when
            // no trial is running.
            if (Net.NetworkRoles.IsServer)
            {
                Net.PlayerRecords.Tick();
                TimeTrial.Update_Server();
                ParkourMinigame.Update_Server();
                PuckOff.Update_Server();
                // Same shape for skeeball: round timer, results linger,
                // throttled HUD push.  Server-only; no-op when idle.
                SkeeballDuel.Update_Server();
                // Darts duel ticks the HUD throttle + the post-WIN
                // results-linger that fires FinalizeDuel.  No-op while
                // Idle / PendingChallenge.
                DartsDuel.Update_Server();
                // Curling duel ticks the throw flow, settle window,
                // spin-curl + sweep effects, HUD broadcasts.  No-op
                // while Idle.
                CurlingDuel.Update_Server();
                // Pucklympics runs after the event minigames so it sees
                // an event's final result the same frame it lands.
                Pucklympics.Update_Server();
                // Drain lobby-action + server-command CMM messages onto
                // the main thread BEFORE TickServer / Broadcast*.
                // Without this, dedicated-server CMM callbacks invoke
                // ApplyLobbyActionServerSide / HandleOwpBindCommand
                // from a reentrant CMM-handler context, and the
                // chained BroadcastLobbySnapshot's SendNamedMessage
                // refused to deliver from inside another handler —
                // host-only lobbies would land but dedicated-server
                // clients never saw their own hosted lobby on the
                // side panel (chat-feedback arrived because vanilla
                // chat uses a separate RPC transport).
                OpenWorldNetworkSync.DrainPendingLobbyActions();
                OpenWorldNetworkSync.DrainPendingServerCommands();

                // Drain queued-lobby match-ready countdowns: when a
                // lobby's countdown hits zero, fires its auto-launch.
                // Also re-broadcasts the snapshot at ~0.5s cadence
                // while any countdown is active so clients see the
                // "STARTS IN Ns" label tick down.
                MyPuckMod.Lobby.ActivityLobby.TickServer();
                // Idle-puck nudge: scans the roster (~1s) and pushes the
                // "press [key] to spawn a puck" prompt to anyone who's gone
                // >10s without touching a puck while not in an activity.
                Net.IdleSpawnPrompt.TickServer();
                // Catch plane: scans the roster (~4 Hz) and snaps anyone who
                // has fallen off the open world (body below y=-25) back to
                // spawn with momentum zeroed, before they drift out of the
                // networked position range.
                Net.FallCatcher.TickServer();
                // Periodic theatre-screen video sync so every viewer's
                // VideoPlayer converges on the same timestamp.  Cheap
                // throttle; no-op while ServerOpenWorldActive is false.
                OpenWorldNetworkSync.TickTheatreSyncBroadcast();
                // Periodic day/night clock rebroadcast (~2 min) so clients'
                // "server time" lighting tracks the host across midnight
                // rollover + long sessions; no-op while inactive.
                OpenWorldNetworkSync.TickServerTimeBroadcast();
                // Re-broadcast the lobby panel's LIVE-card detail (~1s)
                // while any activity is running so the elapsed clock +
                // live standings stay fresh; goes quiet when idle.
                OpenWorldNetworkSync.TickRunningActivityBroadcast();
                // Treat any team-None / spectator-cam / no-body player
                // as if they had disconnected — they can't meaningfully
                // participate in a duel / trial anyway, and leaving them
                // in the rotation just stalls the activity waiting for
                // input they can't produce.  Throttled to ~2 Hz.
                TickSpectatorChecks();

                // Active-thrower turn immunity: collect whose turn it is
                // across the running activities (darts / skeeball /
                // curling — NOT time trial) and make their body + puck
                // untouchable by everyone else so nobody can interfere
                // with their throw.  Runs every frame (empty set restores
                // normal collisions) and BEFORE the puck lock below, which
                // takes ownership of puck-vs-ALL once a puck leaves its
                // queue.
                _turnImmunityScratch.Clear();
                DartsDuel.CollectProtectedThrowers(_turnImmunityScratch);
                SkeeballDuel.CollectProtectedThrowers(_turnImmunityScratch);
                CurlingDuel.CollectProtectedThrowers(_turnImmunityScratch);
                TurnImmunity.Tick(_turnImmunityScratch);

                // TimeTrial puck shield: each active racer's PUCK is
                // made untouchable by every OTHER player's body + stick
                // so bystanders can't shoot or knock the puck off-
                // course mid-run.  The racer's own contact is left
                // intact (they need to handle the puck through gates).
                // Reuses _turnImmunityScratch — TurnImmunity.Tick is
                // done with it by here.
                _turnImmunityScratch.Clear();
                TimeTrial.CollectProtectedRunners(_turnImmunityScratch);
                TimeTrialPuckShield.Tick(_turnImmunityScratch);

                // Puck-puck and stick-stick disabler — while any
                // minigame is active, pucks pass through other pucks
                // and sticks pass through other sticks so opponents
                // can't deflect each other.  Curling stones stay
                // collidable with each other (takeouts) — see the
                // exception in MinigameContactDisabler.Tick.
                MinigameContactDisabler.Tick();

                // Per-frame check: any activity puck that has left its
                // queue area becomes body-untouchable for every player
                // on the server.  Stops bystanders (or the thrower's
                // own body) from bumping curling stones / darts /
                // skeeball pucks mid-flight and skewing the score.
                PuckPlayerCollisionLock.Tick();
            }

            // Drive the post-spawn retry window for the theatre video screen,
            // in case another mod / base-game subsystem creates the screen
            // GameObject a few frames after our open-world spawn.  Cheap and
            // self-disarming once attached or the window expires.
            TheatreVideoScreen.Tick();

            // Apply pending client-side open-world events triggered by
            // server CMM messages.
            if (OpenWorldNetworkSync.PendingClientEnter)
            {
                OpenWorldNetworkSync.PendingClientEnter = false;
                ApplyOpenWorldClientSide();
            }
            if (OpenWorldNetworkSync.PendingClientLeave)
            {
                OpenWorldNetworkSync.PendingClientLeave = false;
                ApplyReturnClientSide();
            }

            // Drain prop-spawn queue + clear latch.  Done on the main thread
            // so Instantiate() is safe; the CMM callbacks only enqueue.
            // Capped per frame: /randomgates broadcasts 200 spawns at once
            // (100 cgate + 100 ncgate) which used to drain in a single frame
            // and cause a visible hitch on lower-spec clients.  Spreading
            // across ~25 frames @ MAX_SPAWNS_PER_FRAME=8 keeps Instantiate
            // cost below ~10 ms per tick while still completing within ~400 ms.
            OpenWorldNetworkSync.ApplyPendingLeagueRaceTrack();

            const int MAX_SPAWNS_PER_FRAME = 8;
            int spawnsThisFrame = 0;
            while (OpenWorldNetworkSync.PendingPropSpawns.Count > 0
                   && spawnsThisFrame < MAX_SPAWNS_PER_FRAME)
            {
                var p = OpenWorldNetworkSync.PendingPropSpawns.Dequeue();
                ApplyPropSpawnClientSide(p.Id, p.Type, p.Pos, p.Rot, p.Scale, p.OwnerClientId);
                spawnsThisFrame++;
            }
            // Moves are cheap (no Instantiate) — drain them all so animated
            // targets stay in sync without backlog.
            while (OpenWorldNetworkSync.PendingPropMoves.Count > 0)
            {
                var m = OpenWorldNetworkSync.PendingPropMoves.Dequeue();
                ApplyPropMoveClientSide(m.Id, m.Pos, m.Rot);
            }
            if (OpenWorldNetworkSync.PendingPropClear)
            {
                OpenWorldNetworkSync.PendingPropClear = false;
                ApplyPropClearClientSide();
            }
            // Per-prop despawns (e.g. per-player target replaced or expired)
            // — cheaper than a full PropClear and only drops the one visual.
            while (OpenWorldNetworkSync.PendingPropDespawns.Count > 0)
            {
                ushort id = OpenWorldNetworkSync.PendingPropDespawns.Dequeue();
                ApplyPropDespawnClientSide(id);
            }

            // Per-player HUD activity updates (target sessions, darts
            // duel scores).  CMM delivered on the network thread; apply
            // on the main thread so the ActivityHud's UI writes are safe.
            while (OpenWorldNetworkSync.PendingActivities.Count > 0)
            {
                var a = OpenWorldNetworkSync.PendingActivities.Dequeue();
                switch (a.Kind)
                {
                    case OpenWorldNetworkSync.ActivityKind.Begin:
                        OpenWorldNetworkSync.ApplyActivityLocally(true,  a.Label, a.DurationSeconds);
                        break;
                    case OpenWorldNetworkSync.ActivityKind.End:
                        OpenWorldNetworkSync.ApplyActivityLocally(false, null,    0f);
                        break;
                    case OpenWorldNetworkSync.ActivityKind.ScoreDisplay:
                        OpenWorldNetworkSync.ApplyScoreActivityLocally(a.Label, a.TimeLine, a.ParticipantKind);
                        break;
                    case OpenWorldNetworkSync.ActivityKind.Warning:
                        OpenWorldNetworkSync.ApplyWarningLocally(a.Label, a.DurationSeconds);
                        break;
                    case OpenWorldNetworkSync.ActivityKind.WarningClear:
                        OpenWorldNetworkSync.ApplyWarningClearLocally();
                        break;
                    case OpenWorldNetworkSync.ActivityKind.RespawnTip:
                        OpenWorldNetworkSync.ApplyRespawnTipLocally(a.ParticipantKind, a.DurationSeconds);
                        break;
                    case OpenWorldNetworkSync.ActivityKind.IdleSpawnPrompt:
                        OpenWorldNetworkSync.ApplyIdleSpawnPromptLocally(a.DurationSeconds);
                        break;
                }
            }

            // Darts challenge popup show/hide events.  Same main-thread
            // deferral as the Activity drain — the OWPUI VisualElement
            // writes aren't safe off-thread.
            while (OpenWorldNetworkSync.PendingDartsPopups.Count > 0)
            {
                var p = OpenWorldNetworkSync.PendingDartsPopups.Dequeue();
                OpenWorldNetworkSync.ApplyDartsChallengePopupLocally(p.Open, p.ChallengerName);
            }

            // Lobby invite popup show/hide.  Same main-thread deferral.
            while (OpenWorldNetworkSync.PendingLobbyInvites.Count > 0)
            {
                var inv = OpenWorldNetworkSync.PendingLobbyInvites.Dequeue();
                var ui = UI.OWPUI.Instance;
                if (ui == null) continue;
                if (inv.Open) ui.ShowLobbyInvitePopup((MyPuckMod.Lobby.LobbyKind)inv.Kind, inv.HostName);
                else          ui.HideLobbyInvitePopup();
            }

            // Lobby snapshot updates — decode + UI refresh on main thread.
            while (OpenWorldNetworkSync.PendingLobbySnapshots.Count > 0)
            {
                var buf = OpenWorldNetworkSync.PendingLobbySnapshots.Dequeue();
                OpenWorldNetworkSync.ApplyLobbySnapshotMainThread(buf);
            }

            // Running-activity LIVE-card detail — same main-thread deferral.
            while (OpenWorldNetworkSync.PendingRunningActivities.Count > 0)
            {
                var buf = OpenWorldNetworkSync.PendingRunningActivities.Dequeue();
                OpenWorldNetworkSync.ApplyRunningActivitiesMainThread(buf);
            }

            // Drain config-preset broadcasts on the main thread — Transform
            // writes aren't safe off-thread, and we delivered the queue from a
            // CMM callback that runs on the network thread.
            while (OpenWorldNetworkSync.PendingConfigPresets.Count > 0)
            {
                var s = OpenWorldNetworkSync.PendingConfigPresets.Dequeue();
                PerPlayerConfigManager.ApplyClientConfigPreset(s.PuckId, s.Preset, s.PuckScale);
            }

            // Client-side puck-vs-player collision lock state.  The
            // server's IgnoreCollision pairs don't propagate through
            // NGO — each client needs to apply / restore them
            // locally so its predicted physics matches the server's
            // authoritative state.  No-op on the server (early
            // return inside DrainClientPuckLocks).
            PuckPlayerCollisionLock.DrainClientPuckLocks();
            OpenWorldNetworkSync.DrainPendingParkourParticipants();
            ParkourMinigame.TickClientVisuals();

            // Curling-stone visual broadcasts.  The CMM packet can
            // arrive before the puck's NetworkObject has replicated to
            // this client, so dequeuing once and giving up loses the
            // visual permanently when the spawn lands a frame later.
            // Move every incoming packet into a retry map keyed by
            // puckId; ApplyPendingCurlingVisuals walks it every frame
            // and removes entries on successful apply or after a short
            // timeout window.
            while (OpenWorldNetworkSync.PendingCurlingStones.Count > 0)
            {
                var cs = OpenWorldNetworkSync.PendingCurlingStones.Dequeue();
                _pendingCurlingVisuals[cs.PuckId] = new PendingCurlingVisual
                {
                    Tint    = new Color(cs.R, cs.G, cs.B, 1f),
                    Scale   = cs.Scale,
                    Skin    = cs.Skin,
                    GiveUpAt = Time.unscaledTime + 5f,
                };
            }
            ApplyPendingCurlingVisuals();

            // Floating world-space score labels (darts / skeeball / curling /
            // time-trial "hit numbers").  Spawn / update / clear on the main
            // thread — GameObject + TMP creation isn't safe on the network
            // thread the CMM callback arrives on.  Clear is honoured even
            // where visuals are off (idempotent); Spawn is gated to render
            // peers only.
            while (OpenWorldNetworkSync.PendingFloatTexts.Count > 0)
            {
                var ft = OpenWorldNetworkSync.PendingFloatTexts.Dequeue();
                if (ft.Style == 2) { FloatingWorldText.Clear(ft.Tag); continue; }
                if (!NetworkRoles.ShouldRenderVisuals) continue;
                FloatingWorldText.Spawn(ft.AnchorKind, ft.AnchorId, ft.Pos,
                    ft.Text, ft.Color, ft.Style, ft.Tag, ft.Lifetime, ft.VOffset);
            }

            // Theatre-screen sync from server.  Apply on main thread so
            // VideoPlayer.time writes happen on the rendering thread.
            // Only the most recent sync matters — drop older ones if a
            // burst arrived.
            if (OpenWorldNetworkSync.PendingTheatreSyncs.Count > 0)
            {
                OpenWorldNetworkSync.PendingTheatreSync latest = default;
                bool any = false;
                while (OpenWorldNetworkSync.PendingTheatreSyncs.Count > 0)
                {
                    latest = OpenWorldNetworkSync.PendingTheatreSyncs.Dequeue();
                    any = true;
                }
                if (any)
                    TheatreVideoScreen.ApplyServerSync(latest.ServerElapsedSec, latest.LocalReceivedAt);
            }

            // Periodic minimap re-assert.  Cheap (~2 calls/sec, each is a
            // FindFirstObjectByType + a style.display write).  Skipped on
            // vanilla servers / while offline — MinimapToggle is unpatched
            // then, so Reapply would just keep restoring the minimap to its
            // game-default state every tick, which is fine but pointless.
            if (Net.ModPresence.Active && Time.unscaledTime >= _nextMinimapCheck)
            {
                _nextMinimapCheck = Time.unscaledTime + 0.5f;
                Net.MinimapToggle.Reapply();
            }

            if (Keyboard.current == null)
                return;

            if (!hasCapturedOriginalSpawn)
            {
                InitializeIfNeeded();
                if (initialized && playerBody != null)
                {
                    originalSpawnPosition = playerBody.position;
                    originalSpawnRotation = playerBody.rotation;
                    hasCapturedOriginalSpawn = true;
                    Debug.Log("Original spawn captured");
                }
            }

            // Per-join welcome.  Fires once on the transition false → true of
            // ModPresence.Active (= this client just confirmed an OWP server,
            // OR we just became the host).  Local UIChat write — never
            // broadcast — so each player only ever sees their own copy.
            // Waits for UIManager.Chat to be ready; without that guard a fast
            // activation (host on scene load) would write before the chat UI
            // is initialised and the message would be silently dropped.
            bool active = Net.ModPresence.Active;
            if (active != _modPresenceWasActive)
            {
                // Debounce: only re-arm the welcome if the previous flip was
                // far enough in the past to count as a real session change.
                // Without this, a momentary network blip (active false→true
                // inside a few hundred ms) re-popped the welcome panel.
                float now = Time.unscaledTime;
                if (now - _modPresenceLastFlipAt > WELCOME_REARM_COOLDOWN_SEC)
                    _welcomeShown = false;
                _modPresenceLastFlipAt = now;
                _modPresenceWasActive = active;
            }

            if (active && !_welcomeShown)
            {
                var chat = GameApi.Find<UIChat>();
                if (chat != null)
                {
                    SendChatMessage("Welcome to the open world practice!");
                    SendChatMessage("Press F1 to open the UI");
                    Invoke(nameof(ScrollChatToBottom), 0.01f);
                    _welcomeShown = true;
                    Debug.Log("[OWP] Welcome message shown (per-player local).");

                    // Pop the F1 panel open on the Welcome tab.  Once per join
                    // (gated by _welcomeShown above), client-only, and no-ops
                    // on a dedicated server because OWPUI disables itself in
                    // batch-mode / null-graphics environments.
                    try { UI.OWPUI.Instance?.ShowOnWelcomeTab(); }
                    catch (System.Exception ex)
                    {
                        Debug.LogWarning("[OWP] Welcome auto-open failed: " + ex.Message);
                    }
                }
            }

            // Client-side key binds are handled by UI.OWPUI (via the
            // keybind manager), which sends chat commands that the server
            // routes to PerPlayerConfigManager.  No local puck writes here.
        }

        // ── Chat helpers ───────────────────────────────────────────────

        private void SendChatMessage(string text)
        {
            var chatManager = GameApi.Find<ChatManager>();
            if (chatManager == null) return;
            // Wrap in <size=75%> so mod-authored messages render below the
            // regular chat type — matches the SendOwpFeedback path.
            chatManager.AddChatMessage(new ChatMessage
            {
                Content = new FixedString512Bytes("<size=75%>" + text + "</size>"),
                IsSystem = true
            });
        }

        // Pending curling-stone visuals waiting on the puck's
        // NetworkObject to replicate to this client.  Keyed by
        // puckId; ApplyPendingCurlingVisuals drains it as pucks
        // appear.  Entries are dropped after GiveUpAt expires so a
        // missed broadcast can't leak the map indefinitely.
        private struct PendingCurlingVisual
        {
            public Color Tint;
            public float Scale;
            public byte  Skin;         // 0 = none (use tint), 1 = blue, 2 = red
            public float GiveUpAt;     // Time.unscaledTime
        }
        private readonly System.Collections.Generic.Dictionary<ushort, PendingCurlingVisual>
            _pendingCurlingVisuals = new System.Collections.Generic.Dictionary<ushort, PendingCurlingVisual>();

        /// <summary>
        /// Walk <see cref="_pendingCurlingVisuals"/> and apply each
        /// entry whose puck has finally appeared on this client.
        /// Drops timed-out entries so a lost-puck packet can't keep
        /// the map growing across rounds.
        /// </summary>
        private void ApplyPendingCurlingVisuals()
        {
            if (_pendingCurlingVisuals.Count == 0) return;
            var pm = GameApi.Find<PuckManager>();
            if (pm == null) return;

            System.Collections.Generic.List<ushort> done = null;
            float now = Time.unscaledTime;
            foreach (var kv in _pendingCurlingVisuals)
            {
                Puck target = null;
                foreach (var puck in GameApi.GetPucks())
                {
                    if (puck == null) continue;
                    if ((ushort)puck.NetworkObjectId != kv.Key) continue;
                    target = puck;
                    break;
                }
                if (target != null)
                {
                    target.transform.localScale = Vector3.one * kv.Value.Scale;
                    // Blue / red stones get the custom curling skin (overrides
                    // the player's puck reskin via a self-asserting component);
                    // neutral stones just take the team tint.
                    if (kv.Value.Skin != 0 && CurlingStoneSkin.HasTextureFor(kv.Value.Skin))
                    {
                        CurlingStoneSkin.Apply(target, kv.Value.Skin);
                    }
                    else
                    {
                        foreach (var r in target.GetComponentsInChildren<Renderer>(true))
                        {
                            if (r == null || r.material == null) continue;
                            try { r.material.color = kv.Value.Tint; } catch { }
                        }
                    }
                    (done ?? (done = new System.Collections.Generic.List<ushort>())).Add(kv.Key);
                }
                else if (now >= kv.Value.GiveUpAt)
                {
                    (done ?? (done = new System.Collections.Generic.List<ushort>())).Add(kv.Key);
                }
            }
            if (done != null)
                foreach (var id in done) _pendingCurlingVisuals.Remove(id);
        }

        private void ScrollChatToBottom()
        {
            var uiChat = GameApi.Find<UIChat>();
            if (uiChat == null) return;
            // b1117 renamed UIChat.ScrollToBottom -> RefreshContentAndScroll
            // (still private, parameterless; recomputes content height + scrolls
            // to bottom when autoScroll is set).
            var method = typeof(UIChat).GetMethod("RefreshContentAndScroll",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            method?.Invoke(uiChat, null);
        }

        IEnumerator SpawnPuckDelayed()
        {
            yield return new WaitForSeconds(0.2f);
            SpawnPuckInFront();
        }

    }
}
