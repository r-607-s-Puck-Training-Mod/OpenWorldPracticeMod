using UnityEngine;
using UnityEngine.InputSystem;
using System.IO;
using System.Collections.Generic;
using System.Collections;


namespace MyPuckMod
{
    public class Class1 : IPuckMod
    {
        private static GameObject controllerObject;

        public bool OnEnable()
        {
            Debug.Log("Puck Attack Mod Enabled");

            if (controllerObject == null)
            {
                controllerObject = new GameObject("PuckAttackController");
                Object.DontDestroyOnLoad(controllerObject); 
                controllerObject.AddComponent<PuckAttackBehaviour>();
            }
            return true;
        }

        public bool OnDisable()
        {
            if (controllerObject != null)
            {
                Object.Destroy(controllerObject);
                controllerObject = null;
            }

            Time.timeScale = 1f;
            Time.fixedDeltaTime = 0.02f;

            Debug.Log("Puck Attack Mod Disabled");
            return true;
        }
    }
        public class MovingTarget : MonoBehaviour
    {
        public Rigidbody playerBody;
        public PuckAttackBehaviour mod;
        private bool clampEnabled = true;
        void OnCollisionEnter(Collision collision)
        {
            if (collision.rigidbody != null && collision.rigidbody == playerBody)
            {
                return;
            }

            if (collision.gameObject.name.ToLower().Contains("puck"))
            {
                mod.SpawnPuckInFront();
                Respawn();
            }
        }
        Vector3 ClampToRink(Vector3 pos)
        {
            // If clamp is disabled, return original position
            if (!clampEnabled)
                return pos;

            // Define the valid player region
            float regionMinX = -25f;
            float regionMaxX = 25f;
            float regionMinZ = -50f;
            float regionMaxZ = 50f;

            // Only clamp if player is inside this region
            if (playerBody != null)
            {
                Vector3 playerPos = playerBody.position;
                if (playerPos.x < regionMinX || playerPos.x > regionMaxX ||
                    playerPos.z < regionMinZ || playerPos.z > regionMaxZ)
                {
                    return pos; // outside allowed area → no clamping
                }
            }

            // Define clamp boundaries (these are your rink edges)
            float minX = -22f;
            float maxX = 22f;
            float minZ = -43f;
            float maxZ = 43f;

            pos.x = Mathf.Clamp(pos.x, minX, maxX);
            pos.z = Mathf.Clamp(pos.z, minZ, maxZ);

            return pos;
        }

        void Respawn()
        {
            if (playerBody == null) return;

            Vector3 forward = playerBody.transform.forward;
            forward.y = 0f;
            forward.Normalize();

            float randomAngle = Random.Range(-60f, 60f);
            float randomDistance = Random.Range(8f, 18f);

            Quaternion rot = Quaternion.Euler(0f, randomAngle, 0f);
            Vector3 direction = rot * forward;

            Vector3 spawnPos = playerBody.position + direction * randomDistance;

            // Snap to ice
            if (Physics.Raycast(spawnPos + Vector3.up * 5f, Vector3.down, out RaycastHit hit, 20f))
                spawnPos.y = hit.point.y + 0.05f;
            else
                spawnPos.y = 0.05f; // fallback

            // Clamp to court boundaries
            spawnPos = ClampToRink(spawnPos);       

            transform.position = spawnPos;
        }

        void Update()
        {
            if (playerBody == null) return;

            float distance = Vector3.Distance(transform.position, playerBody.position);

            if (distance > 25f)
            {
                Respawn();
            }
        }
    }

        public class PuckAttackBehaviour : MonoBehaviour
    {
        
        AssetBundle bundle;
        private System.Action<Dictionary<string, object>> onSceneLoadedAction;
        Vector3 savedPosition;
        Quaternion savedRotation;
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
        //GameObject platformColPrefab;
        private GameObject sunLightObject;

        float warmupTimer = 0f;
        private Rigidbody puckBody;
        private Rigidbody playerBody;
        private bool scrollChatNextFrame = false;
        private bool initialized;
        private bool clampEnabled = true;
        private GameObject currentTarget;
        public static List<GameObject> spawnedObjects = new List<GameObject>();
        private System.Action<Dictionary<string, object>> onChatCommandAction;
        string commandBuffer = "";
        bool typingCommand = false;
        bool sentWarmupMessage = false;
        bool hasSavedSpawn = false;
        bool timerRunning = true;
        Vector3 originalSpawnPosition;
        Quaternion originalSpawnRotation;
        bool hasCapturedOriginalSpawn = false;
        
        bool IsWarmupByPuckCount()
        {
            Rigidbody[] bodies = Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None);
            int puckCount = 0;

            foreach (Rigidbody rb in bodies)
            {
                if (rb.gameObject.name.ToLower().Contains("puck"))
                    puckCount++;
            }

            return puckCount > 1;
        }

        bool IsAtLeastOnePuck()
        {
            Rigidbody[] bodies = Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None);
            int puckCount = 0;

            foreach (Rigidbody rb in bodies)
            {
                if (rb.gameObject.name.ToLower().Contains("puck"))
                    puckCount++;
            }

            return puckCount >= 1;
        }
        Vector3 ClampToRink(Vector3 pos)
        {
            if (!clampEnabled)
                return pos; // 🚫 no clamping in open world

            float minX = -25f;
            float maxX = 25f;
            float minZ = -50f;
            float maxZ = 50f;

            pos.x = Mathf.Clamp(pos.x, minX, maxX);
            pos.z = Mathf.Clamp(pos.z, minZ, maxZ);

            return pos;
        }
        void OnApplicationQuit()
        {
            if (playerBody != null && hasCapturedOriginalSpawn)
            {
                clampEnabled = true;
                ReturnToSpawn();
                Debug.Log("/return executed automatically on quit/disconnect");
            }
        }

        void Awake()
        {
            Debug.Log("PuckAttackBehaviour started");
            LoadBundle();
        }
        private void OnSceneLoaded(Dictionary<string, object> message)
        {
            if (!message.ContainsKey("scene")) return;

            UnityEngine.SceneManagement.Scene scene = (UnityEngine.SceneManagement.Scene)message["scene"];

            // Check if this is the changing room scene
            if (scene.buildIndex == 1) // 1 is the changing room scene per your SceneManager
            {
                RemoveSunlight();
                clampEnabled = true;
                
                Scoreboard scoreboard = Object.FindFirstObjectByType<Scoreboard>();

                if (scoreboard != null)
                {
                scoreboard.TurnOn();
                Debug.Log("Scoreboard turned back on");
                }
            }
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

        void OnEnable()
        {
            onSceneLoadedAction = new System.Action<Dictionary<string, object>>(OnSceneLoaded);

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_OnSceneLoaded", onSceneLoadedAction
            );

            // ✅ ADD THIS
            onChatCommandAction = new System.Action<Dictionary<string, object>>(OnChatCommand);

            MonoBehaviourSingleton<EventManager>.Instance.AddEventListener(
                "Event_Server_OnChatCommand", onChatCommandAction
            );
        }

        void OnDisable()
        {
            if (onSceneLoadedAction != null)
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_OnSceneLoaded", onSceneLoadedAction
                );
                onSceneLoadedAction = null;
            }

            // ✅ REMOVE CHAT LISTENER
            if (onChatCommandAction != null)
            {
                MonoBehaviourSingleton<EventManager>.Instance.RemoveEventListener(
                    "Event_Server_OnChatCommand", onChatCommandAction
                );
                onChatCommandAction = null;
            }
        }

        private void OnSceneUnloaded(UnityEngine.SceneManagement.Scene scene)
        {
            if (playerBody != null && hasCapturedOriginalSpawn)
            {
                clampEnabled = true;
                ReturnToSpawn();
                Debug.Log("/return executed automatically on scene unload: " + scene.name);
            }
        }

        IEnumerator SpawnPuckDelayed()
        {
            yield return new WaitForSeconds(0.2f);
            SpawnPuckInFront();
        }
        private void OnChatCommand(Dictionary<string, object> message)
        {
            string command = (string)message["command"];
            ulong clientId = (ulong)message["clientId"];

            Debug.Log("Chat command received: " + command);

                if (command == "/spawnzigzag" || command == "/szz")
                {
                    SpawnZigzag();
                }  

                if (command == "/p1")
                {
                    SpawnPreset1();
                    SpawnPreset1C();
                }   
                             
                if (command == "/gr")
                {
                    SpawnGridReference();
                }

                if (command == "/rg")
                {
                    SpawnRandomGates();
                }

                if (command == "/randomgates")
                {
                    SpawnRandomGates();
                }

                if (command == "/targethard")
                {
                    SpawnTarget(1f);
                }

                if (command == "/target")
                {
                    SpawnTarget(1.5f);
                }

                if (command == "/targeteasy")
                {
                    SpawnTarget(2f);
                }

                if (command == "/clearobjects" || command    == "/co")
                {
                    ClearObjects();
                    
                    Debug.Log("ClearObjects command executed");
                }
                
                if (command == "/openworld")
                {
                    clampEnabled = false;
                    ClearObjects();
                    SetMinimapEnabled(false);

                    StartCoroutine(SendCourseHintDelayed());

                    if (sunLightObject != null)
                    {
                        Destroy(sunLightObject);
                        sunLightObject = null;
                    }

                    SpawnOpenWorld();
                }

                if (command == "/return")
                {
                    clampEnabled = true;
                    SetMinimapEnabled(true);
                    ReturnToSpawn();
                }

                if (command == "/modhelp")
                {
                    string helpMessage = @"/clearobjects or /co - Clear all Objects
/randomgates or /rg - Spawn 100 Gates
/targeteasy - Spawn large target
/target - Spawn medium target
/targethard - Spawn small target
/p1 - Spawn preset 1 (obstacle course)
/spawnzigzag or /szz - Spawn zigzag
Middle Mouse - Spawn Puck In Front
G - Ground Pass Front
F - Ground Pass Back
C - High Pass Front
X - High Pass Back
R - Random Hit
Z - Lift Puck
CTRL+1 - Slow Motion 50%
CTRL+2 - Slow Motion 75%
CTRL+3 - Normal Speed
CTRL+Tab - Set Spawn Point
CTRL+CapsLock - Teleport to Spawn Point
🔴/openworld - go to open world🔴
/return - return from open world
!!Scroll Up In Chat To See Full Message!!";

                    UIChat.Instance.AddChatMessage(helpMessage);

                    // Schedule scroll for next frame
                    Invoke(nameof(ScrollChatToBottom), 0.01f);

                    Debug.Log("Mod help scheduled to scroll");
                }

                if (scrollChatNextFrame)
                {
                    // Call private ScrollToBottom via reflection
                    var method = typeof(UIChat).GetMethod("ScrollToBottom", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    method?.Invoke(UIChat.Instance, null);

                    // Reset the flag
                    scrollChatNextFrame = false;
                }

                typingCommand = false;
                commandBuffer = "";

                Debug.Log("Preset1Prefab loaded: " + (preset1Prefab != null));
                Debug.Log("Preset1CPrefab loaded: " + (preset1CPrefab != null));          
            }  

        void Update()
        {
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

            if (IsWarmupByPuckCount() && timerRunning)
            {
                warmupTimer += Time.deltaTime;

                // ✅ message belongs HERE
                if (!sentWarmupMessage && warmupTimer >= 5f)
                {
                    UIChat.Instance.AddChatMessage("🔴FROM r_607`s Puck Training Mod🔴");
                    UIChat.Instance.AddChatMessage("Type /modhelp for commands and hotkeys");
                    UIChat.Instance.AddChatMessage("Type /openworld for Open World");
                    UIChat.Instance.AddChatMessage("WARNING /rg and /randomgates dont work as expected");

                    Invoke(nameof(ScrollChatToBottom), 0.01f);

                    sentWarmupMessage = true;

                    Debug.Log("Warmup help message sent after 5 seconds");
                }
            }
            else if (!timerRunning)
            {
                // ✅ paused → do nothing
            }
            else
            {
                // ✅ left warmup → reset
                warmupTimer = 0f;
                sentWarmupMessage = false;
            }           
            
            bool ctrl = Keyboard.current.leftCtrlKey.isPressed || Keyboard.current.rightCtrlKey.isPressed;

            // 🔹 SET SPAWN POINT (CTRL + TAB)
            if (ctrl && Keyboard.current.tabKey.wasPressedThisFrame)
            {
                InitializeIfNeeded();
                if (!initialized) return;

                savedPosition = playerBody.position;
                savedRotation = playerBody.rotation;
                hasSavedSpawn = true;

                UIChat.Instance.AddChatMessage("Spawn Point Set"); // ✅ THIS LINE
                Invoke(nameof(ScrollChatToBottom), 0.01f); // optional (keeps chat scrolled)

                Debug.Log("Spawn point saved");
            }

            // 🔹 TELEPORT TO SPAWN (CTRL + CAPSLOCK)
            if (ctrl && Keyboard.current.capsLockKey.wasPressedThisFrame)
            {
                if (!hasSavedSpawn)
                {
                    Debug.Log("No spawn point set!");
                    return;
                }

                InitializeIfNeeded();
                if (!initialized) return;

                // ✅ Spawn 1m above saved point
                playerBody.position = savedPosition + Vector3.up * 1f;

                // ✅ Keep only Y rotation (upright player)
                float yRotation = savedRotation.eulerAngles.y;
                playerBody.rotation = Quaternion.Euler(0f, yRotation, 0f);

                // stop movement (important!)
                playerBody.linearVelocity = Vector3.zero;
                playerBody.angularVelocity = Vector3.zero;

                // spawn puck in front
                StartCoroutine(SpawnPuckDelayed());

                Debug.Log("Teleported to spawn point");
            }


            // ORIGINAL GROUND PASSES (UNCHANGED)
            if (Keyboard.current.gKey.wasPressedThisFrame)
                FirePuck(true);

            if (Keyboard.current.fKey.wasPressedThisFrame)
                FirePuck(false);

            // NEW AIR PASSES
            if (Keyboard.current.cKey.wasPressedThisFrame)
                AirPass(true, 180f, 0.65f); // slower front air pass

            if (Keyboard.current.xKey.wasPressedThisFrame)
                AirPass(false, 100f, 1f); // behind air pass

            if (Mouse.current.middleButton.wasPressedThisFrame)
            {
                SpawnPuckInFront();
            }

            if (Keyboard.current.zKey.wasPressedThisFrame)
            {
                LiftPuck();
                StartCoroutine(RandomizeRotationDelayed());
            }

            if (Keyboard.current.rKey.wasPressedThisFrame)
            {
                RandomHitPuck();
            }

            if (ctrl && Keyboard.current.digit1Key.wasPressedThisFrame)
            {
                Time.timeScale = 0.5f;
                Time.fixedDeltaTime = 0.02f * Time.timeScale;
            }

            if (ctrl && Keyboard.current.digit2Key.wasPressedThisFrame)
            {
                Time.timeScale = 0.75f;
                Time.fixedDeltaTime = 0.02f * Time.timeScale;
            }

            if (ctrl && Keyboard.current.digit3Key.wasPressedThisFrame)
            {
                Time.timeScale = 1f;
                Time.fixedDeltaTime = 0.02f;
            }          
        }
private void ScrollChatToBottom()
{
    var method = typeof(UIChat).GetMethod("ScrollToBottom", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    method?.Invoke(UIChat.Instance, null);
}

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

        // 🔥 YOUR ORIGINAL GROUND PASS SYSTEM RESTORED
        void FirePuck(bool spawnInFront)
        {
            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 playerForward = playerBody.transform.forward;
            playerForward.y = 0f;
            playerForward.Normalize();

            float randomAngle = Random.Range(-90f, 90f);
            if (!spawnInFront)
                randomAngle += 180f;

            Quaternion rotation = Quaternion.Euler(0f, randomAngle, 0f);
            Vector3 direction = rotation * playerForward;

            float distance = 10f;
            Vector3 spawnPos = playerBody.position + direction * distance;
            spawnPos = ClampToRink(spawnPos);

            puckBody.position = spawnPos;

            Vector3 finalDirection;

            
            float playerSpeed = playerBody.linearVelocity.magnitude;

            float predictionTime = 0.8f + (playerSpeed * 0.22f);
            predictionTime = Mathf.Clamp(predictionTime, 0.65f, 1.1f);

            float forwardSpeed = Vector3.Dot(playerBody.linearVelocity, playerBody.transform.forward);
            Vector3 forwardVelocity = playerBody.transform.forward * forwardSpeed;

            Vector3 leadOffset = forwardVelocity * predictionTime;

            float minLeadDistance = 2.5f;
            float maxLeadDistance = 6.5f;

            float leadMagnitude = Mathf.Clamp(leadOffset.magnitude, minLeadDistance, maxLeadDistance);
            leadOffset = playerBody.transform.forward * leadMagnitude;

            Vector3 predictedPosition = playerBody.position + leadOffset;

            finalDirection = (predictedPosition - spawnPos).normalized;

            finalDirection.y = 0f; // ensure ground only

            puckBody.linearVelocity = Vector3.zero;
            puckBody.angularVelocity = Vector3.zero;

            float force = Random.Range(5f, 7.5f);
            puckBody.AddForce(finalDirection * force, ForceMode.Impulse);
        }

        // 🔥 NEW AIR PASS (separate from ground system)
        void AirPass(bool fromFront, float toleranceDegrees, float forceMultiplier)
        {
            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 playerForward = playerBody.transform.forward;
            playerForward.y = 0f;
            playerForward.Normalize();

            float halfTolerance = toleranceDegrees / 2f;
            float randomAngle = Random.Range(-halfTolerance, halfTolerance);

            if (!fromFront)
                randomAngle += 180f;
            else
                randomAngle += Random.Range(-20f, 20f);
            
            Quaternion rotation = Quaternion.Euler(0f, randomAngle, 0f);
            Vector3 direction = rotation * playerForward;

            // 🔥 Forward force (4–8)
            float forwardForce = Random.Range(4f, 8f);

            float playerSpeed = playerBody.linearVelocity.magnitude;

            float liftForce;

            if (fromFront)
            {
                liftForce = Random.Range(2f, 4f);

                float normalized = Mathf.InverseLerp(4f, 8f, forwardForce);
                float dynamicMinLift = Mathf.Lerp(2f, 1f, normalized);

                liftForce = Mathf.Max(liftForce, dynamicMinLift);
            }
            else
            {
                liftForce = Random.Range(3f, 4f); // unchanged backpass
            }

            // Backpass speed boost (unchanged)
            if (!fromFront)
                forwardForce += playerSpeed * 0.3f;

            forwardForce *= forceMultiplier;

            // 🔹 Forward spawn distance scaling (front only)
            float spawnDistance = 10f;

            if (fromFront)
            {
                float normalizedForward = Mathf.InverseLerp(4f, 8f, forwardForce);
                float normalizedLift = Mathf.InverseLerp(1f, 3f, liftForce);

                // combine both influences
                float combined = (normalizedForward + normalizedLift) * 0.2f;

                spawnDistance = Mathf.Lerp(1f, 16f, combined);
            }

            // 🔹 Separate forward and sideways components
            Vector3 forwardComponent;

            if (fromFront)
                forwardComponent = playerForward * spawnDistance;   // front pass
            else
                forwardComponent = -playerForward * spawnDistance;  // back pass

            Vector3 sideDirection = Vector3.ProjectOnPlane(direction, playerForward).normalized;
            Vector3 sideComponent = sideDirection * 10f;

            Vector3 spawnPos = playerBody.position + forwardComponent + sideComponent;

            // first clamp
            spawnPos = ClampToRink(spawnPos);

            // 🔥 Add forward-only speed bonus
            if (fromFront)
            {
                float speedBonus = playerSpeed * 0.75f;
                spawnPos += playerForward * speedBonus;
            }

            // set height
            spawnPos.y = 0.2f;

            // ✅ FINAL clamp (this is the important one)
            spawnPos = ClampToRink(spawnPos);

            puckBody.position = spawnPos;

            // 🔥 SAME prediction logic
            float predictionTime = 0.8f + (playerSpeed * 0.22f);
            predictionTime = Mathf.Clamp(predictionTime, 0.65f, 1.1f);

            float forwardSpeed = Vector3.Dot(playerBody.linearVelocity, playerForward);
            Vector3 forwardVelocity = playerForward * forwardSpeed;

            Vector3 leadOffset = forwardVelocity * predictionTime;

            float minLeadDistance = 1f;
            float maxLeadDistance = 6f;

            float leadMagnitude = Mathf.Clamp(leadOffset.magnitude, minLeadDistance, maxLeadDistance);
            leadOffset = playerForward * leadMagnitude;

            Vector3 predictedPosition = playerBody.position + leadOffset;

            // Extra lead for air passes
            float extraLead = 1.75f + playerBody.linearVelocity.magnitude * 0.25f;

            predictedPosition += playerForward * extraLead;

            // 🔥 Horizontal direction only
            Vector3 flatTarget = predictedPosition;
            flatTarget.y = spawnPos.y;

            Vector3 flatDirection = (flatTarget - spawnPos).normalized;

            puckBody.linearVelocity = Vector3.zero;
            puckBody.angularVelocity = Vector3.zero;

            

           Vector3 finalForce = flatDirection * forwardForce + Vector3.up * liftForce;

            // random starting rotation
            puckBody.rotation = Random.rotation;

            // small random spin
            Vector3 randomSpin = new Vector3(
                Random.Range(-2f, 2f),
                Random.Range(-5f, 5f),
                Random.Range(-2f, 2f)
            );

            puckBody.angularVelocity = randomSpin;

            puckBody.AddForce(finalForce, ForceMode.Impulse);
        }
        void LoadBundle()
        {
            string modPath = Path.GetDirectoryName(
                System.Reflection.Assembly.GetExecutingAssembly().Location
            );

            string windowsPath = Path.Combine(modPath, "Windows", "puckobjects");
            string linuxPath = Path.Combine(modPath, "Linux", "puckobjects");
            string rootPath = Path.Combine(modPath, "puckobjects");

            Debug.Log("modPath: " + modPath);
            Debug.Log("Windows path: " + windowsPath + " | Exists: " + File.Exists(windowsPath));
            Debug.Log("Linux path: " + linuxPath + " | Exists: " + File.Exists(linuxPath));
            Debug.Log("Root path: " + rootPath + " | Exists: " + File.Exists(rootPath));

            // Try Windows first
            if (File.Exists(windowsPath))
            {
                bundle = AssetBundle.LoadFromFile(windowsPath);
                Debug.Log("Loaded Windows bundle");
            }
            else if (File.Exists(linuxPath))
            {
                bundle = AssetBundle.LoadFromFile(linuxPath);
                Debug.Log("Loaded Linux bundle");
            }
            else if (File.Exists(rootPath))
            {
                bundle = AssetBundle.LoadFromFile(rootPath);
                Debug.Log("Loaded ROOT bundle");
            }
            else
            {
                Debug.LogError("NO BUNDLE FOUND ANYWHERE");
                return;
            }

            if (bundle == null)
            {
                Debug.LogError("Bundle failed to load!");
                return;
            }

            Debug.Log("Bundle loaded successfully!");
            LoadAssetsFromBundle();
        }
        void LoadAssetsFromBundle()
        {
            if (bundle == null)
            {
                Debug.LogError("Bundle is null in LoadAssetsFromBundle!");
                return;
            }

            foreach (string asset in bundle.GetAllAssetNames())
            {
                Debug.Log("FOUND ASSET: " + asset);

                string lower = asset.ToLower();
                string assetName = Path.GetFileNameWithoutExtension(asset).ToLower();

                if (lower.Contains("zigzag"))
                    zigzagPrefab = bundle.LoadAsset<GameObject>(asset);

                if (lower.Contains("gridrefrence"))
                    gridReferencePrefab = bundle.LoadAsset<GameObject>(asset);

                if (assetName.Contains("target"))
                    targetPrefab = bundle.LoadAsset<GameObject>(asset);

                if (assetName.Contains("cgate"))
                    cgatePrefab = bundle.LoadAsset<GameObject>(asset);

                if (assetName.Contains("ncgate"))
                    ncgatePrefab = bundle.LoadAsset<GameObject>(asset);

                if (assetName.Contains("ncpreset1"))
                    preset1Prefab = bundle.LoadAsset<GameObject>(asset);
                else if (assetName.Contains("cpreset1"))
                    preset1CPrefab = bundle.LoadAsset<GameObject>(asset);

                // ⚠️ IMPORTANT: correct ordering
                if (assetName.Contains("platformnc"))
                    platformNCPrefab = bundle.LoadAsset<GameObject>(asset);
                else if (assetName.Contains("platforms"))
                    platformsPrefab = bundle.LoadAsset<GameObject>(asset);
                else if (assetName.Contains("platformt"))
                    platformTPrefab = bundle.LoadAsset<GameObject>(asset);
                else if (assetName.Contains("platform"))
                    platformPrefab = bundle.LoadAsset<GameObject>(asset);
            }
        }
       void SpawnZigzag()
        {
            
            Debug.Log("SpawnZigzag called");

            if (!IsWarmupByPuckCount()) return;

            if (zigzagPrefab == null)
            {
                Debug.LogError("zigzagPrefab is null!");
                return;
            }

            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 spawnPos = playerBody.position;

            // Snap to ground
            if (Physics.Raycast(playerBody.position, Vector3.down, out RaycastHit hit, 10f))
            {
                spawnPos = hit.point;
            }

            // Keep object slightly above ice
            spawnPos.y += 0.05f;

            // Rotate ONLY on Y axis
            float playerYRotation = playerBody.transform.eulerAngles.y;
            Quaternion rotation = Quaternion.Euler(0f, playerYRotation, 0f);

            GameObject obj = Instantiate(zigzagPrefab, spawnPos, rotation);
            spawnedObjects.Add(obj);

            // Adjust so the object sits perfectly on the ground
            Collider col = obj.GetComponentInChildren<Collider>();

            if (col != null)
            {
                float bottomOffset = col.bounds.min.y - obj.transform.position.y;
                obj.transform.position -= new Vector3(0f, bottomOffset, 0f);
            }

            Debug.Log("Zigzag spawned");
        }
        void SpawnGridReference()
        {
            Debug.Log("SpawnGridReference called");

            if (gridReferencePrefab == null)
            {
                Debug.LogError("gridReferencePrefab is null!");
                return;
            }

            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 spawnPos = playerBody.position;

            // Snap to ice
            if (Physics.Raycast(playerBody.position, Vector3.down, out RaycastHit hit, 10f))
            {
                spawnPos = hit.point;
            }

            spawnPos.y += 0.05f;

            float playerYRotation = playerBody.transform.eulerAngles.y;
            Quaternion rotation = Quaternion.Euler(0f, playerYRotation, 0f);

            GameObject obj = Instantiate(gridReferencePrefab, spawnPos, rotation);

            spawnedObjects.Add(obj);

            Debug.Log("GridReference spawned");
        }
        void ClearObjects()
        {
            foreach (GameObject obj in spawnedObjects)
            {
                if (obj != null)
                    Destroy(obj);
            }

            spawnedObjects.Clear();
            Debug.Log("All spawned objects cleared");
        }
        void SpawnPreset1()
        {
            Debug.Log("SpawnPreset1 called");

            if (preset1Prefab == null)
            {
                Debug.LogError("ncPreset1 is null!");
                return;
            }

            Vector3 spawnPos = Vector3.zero; // Center of ice
            spawnPos.y = 0.05f;              // Slightly above ice

            Quaternion rotation = Quaternion.Euler(0f, 0f, 0f); // Optional: align rotation with rink

            GameObject obj = Instantiate(preset1Prefab, spawnPos, rotation);
            spawnedObjects.Add(obj);

            Debug.Log("ncPreset1 spawned at center");
        }

        void SpawnPreset1C()
        {
            if (preset1CPrefab == null)
            {
                Debug.LogError("cPreset1 is null!");
                return;
            }

            Vector3 spawnPos = new Vector3(0f, 5f, 0f);
            if (Physics.Raycast(spawnPos, Vector3.down, out RaycastHit hit, 10f))
                spawnPos = hit.point;
            spawnPos.y += 0.05f;

            GameObject obj = Instantiate(preset1CPrefab, spawnPos, Quaternion.identity);
            spawnedObjects.Add(obj);

            // ✅ Only add mesh colliders if missing
            AddMeshCollidersIfMissing(obj);

            // ✅ Add Rigidbody only if prefab doesn't have one
            Rigidbody rb = obj.GetComponent<Rigidbody>();
            if (rb == null)
            {
                rb = obj.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.useGravity = false;
            }

            // ✅ Make sure puck uses continuous collision
            if (puckBody != null)
                puckBody.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

            Debug.Log("cPreset1 spawned with proper collisions");
        }

        void AddMeshCollidersIfMissing(GameObject obj)
        {
            MeshFilter[] meshes = obj.GetComponentsInChildren<MeshFilter>(true);

            foreach (MeshFilter mf in meshes)
            {
                if (mf.sharedMesh == null)
                    continue;

                MeshCollider existing = mf.GetComponent<MeshCollider>();

                if (existing == null)
                {
                    MeshCollider col = mf.gameObject.AddComponent<MeshCollider>();
                    col.sharedMesh = mf.sharedMesh;
                    col.convex = false;

                    // create physics material for bouncing
                    PhysicsMaterial bounceMat = new PhysicsMaterial();
                    bounceMat.bounciness = 0.15f;
                    bounceMat.bounceCombine = PhysicsMaterialCombine.Maximum;
                    bounceMat.dynamicFriction = 0f;
                    bounceMat.staticFriction = 0f;
                    bounceMat.frictionCombine = PhysicsMaterialCombine.Minimum;

                    col.material = bounceMat;
                    mf.gameObject.layer = LayerMask.NameToLayer("Ice");
                }
            }
        }

        IEnumerator EnableCollisionsNextFrame(GameObject obj)
        {
            yield return null;
            MeshCollider[] cols = obj.GetComponentsInChildren<MeshCollider>();
            foreach (var col in cols)
                col.enabled = true;
        }
        void SpawnTarget(float scale)
        {
            if (targetPrefab == null) return;
            InitializeIfNeeded();
            if (!initialized) return;

            // Define court boundaries (adjust to your rink dimensions)

            Vector3 forward = playerBody.transform.forward;
            forward.y = 0f;
            forward.Normalize();

            // Random angle and distance
            float randomAngle = Random.Range(-60f, 60f);
            float baseDistance = Random.Range(10f, 25f);
            float speedFactor = playerBody.linearVelocity.magnitude;
            float extraDistance = speedFactor * 0.5f;
            float randomDistance = baseDistance + extraDistance;

            Quaternion rot = Quaternion.Euler(0f, randomAngle, 0f);
            Vector3 direction = rot * forward;

            Vector3 spawnPos = playerBody.position + direction * randomDistance;

            // Snap to ice first
            if (Physics.Raycast(spawnPos + Vector3.up * 5f, Vector3.down, out RaycastHit hit, 20f))
                spawnPos.y = hit.point.y + 0.05f; // Slightly above ice
            else
                spawnPos.y = 0.05f; // fallback if raycast fails

            // THEN clamp to court boundaries
            spawnPos = ClampToRink(spawnPos);

            GameObject obj = Instantiate(targetPrefab, spawnPos, Quaternion.identity);
            obj.transform.localScale *= scale;
            spawnedObjects.Add(obj);

            AddMeshCollidersIfMissing(obj);

            Rigidbody rb = obj.GetComponent<Rigidbody>();
            if (rb == null)
            {
                rb = obj.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.useGravity = false;
            }

            MovingTarget target = obj.AddComponent<MovingTarget>();
            target.playerBody = playerBody;
            target.mod = this;

            currentTarget = obj;

            Debug.Log("Target spawned inside court bounds");
        }
        void SpawnRandomGates()
        {
        if (cgatePrefab == null || ncgatePrefab == null)
        {
            Debug.LogError("Gate prefabs not loaded!");
            return;
        }

            InitializeIfNeeded();
            if (!initialized) return;

            float minX = -20f;
            float maxX = 20f;
            float minZ = -45f;
            float maxZ = 45f;

            int gatesToSpawn = 100;
            float minSpacing = 3f;

            List<Vector3> placedPositions = new List<Vector3>();

            int attempts = 0;
            int maxAttempts = 500;

            while (placedPositions.Count < gatesToSpawn && attempts < maxAttempts)
            {
                attempts++;

                float x = Random.Range(minX, maxX);
                float z = Random.Range(minZ, maxZ);

                Vector3 spawnPos = new Vector3(x, playerBody.position.y + 5f, z);

                // snap to ice
                if (Physics.Raycast(spawnPos, Vector3.down, out RaycastHit hit, 20f))
                    spawnPos = hit.point + Vector3.up * 0.05f;
                else
                    continue;

                bool tooClose = false;

                foreach (Vector3 pos in placedPositions)
                {
                    if (Vector3.Distance(pos, spawnPos) < minSpacing)
                    {
                        tooClose = true;
                        break;
                    }
                }

                if (tooClose)
                    continue;

                placedPositions.Add(spawnPos);

                Quaternion rot = Quaternion.Euler(0f, Random.Range(0f, 360f), 0f);

                GameObject cgate = Instantiate(cgatePrefab, spawnPos, rot);
                spawnedObjects.Add(cgate);

                GameObject ncgate = Instantiate(ncgatePrefab, spawnPos, rot);
                spawnedObjects.Add(ncgate);

                // collisions ONLY for cgate
                AddMeshCollidersIfMissing(cgate);

                Rigidbody rb = cgate.GetComponent<Rigidbody>();
                if (rb == null)
                {
                    rb = cgate.AddComponent<Rigidbody>();
                    rb.isKinematic = true;
                    rb.useGravity = false;
                }
            }

            Debug.Log("Spawned " + placedPositions.Count + " random gates");
        }
        public void SpawnPuckInFront()
        {
            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 forward = playerBody.transform.forward;
            forward.y = 0f;
            forward.Normalize();

            Vector3 spawnPos = playerBody.position + forward * 2.1f;

            // ✅ clamp BEFORE raycast
            //spawnPos = ClampToRink(spawnPos);

            // Snap to ice
            if (Physics.Raycast(spawnPos + Vector3.up, Vector3.down, out RaycastHit hit, 10f))
            {
                spawnPos = hit.point;
            }

            spawnPos.y += 0.2f;

            // ✅ clamp AGAIN after everything
            //spawnPos = ClampToRink(spawnPos);

            puckBody.position = spawnPos;

            // 🔥 Match player velocity exactly
            puckBody.linearVelocity = playerBody.linearVelocity + forward * 0.25f;

            // optional: stop spin
            puckBody.angularVelocity = Vector3.zero;

            Debug.Log("Puck spawned with player speed");
        }
        void LiftPuck()
        {
            InitializeIfNeeded();
            if (!initialized) return;

            float liftForce = Random.Range(1.5f, 3f); // ✅ random lift

            puckBody.AddForce(Vector3.up * liftForce, ForceMode.Impulse);
        }
        IEnumerator RandomizeRotationDelayed()
        {
            yield return new WaitForSeconds(0.05f);

            if (puckBody == null) yield break;

            // ✅ completely random rotation on ALL axes
            puckBody.rotation = Quaternion.Euler(
                Random.Range(-50f, 50f), // X
                Random.Range(-50f, 50f), // Y
                Random.Range(-10f, 10f) // Z
            );
        }
        void RandomHitPuck()
        {
            InitializeIfNeeded();
            if (!initialized) return;

            // random direction (normalized so it's consistent)
            Vector3 randomDirection = new Vector3(
                Random.Range(-1f, 1f),
                Random.Range(0f, 1f), // keep it above ground
                Random.Range(-1f, 1f)
            ).normalized;

            // random force between 0.6 and 2
            float force = Random.Range(0.6f, 2f);

            // apply force
            puckBody.AddForce(randomDirection * force, ForceMode.Impulse);
        }
        void SpawnOpenWorld()
        {
            StartCoroutine(ShowReturnMessageDelayed());

            if (platformPrefab == null || platformNCPrefab == null || platformsPrefab == null || platformTPrefab == null)
            {
                Debug.LogError("One or more platform prefabs are null!");
                return;
            }

            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 spawnPos = Vector3.zero;
            spawnPos.y = 0.05f;

            Quaternion spawnRot = Quaternion.identity;

            // 1️⃣ platform
            GameObject platformObj = Instantiate(platformPrefab, spawnPos, spawnRot);
            spawnedObjects.Add(platformObj);
            AddMeshCollidersIfMissing(platformObj);
            ApplyLighting(platformObj);

            // 2️⃣ platformnc
            GameObject platformNCObj = Instantiate(platformNCPrefab, spawnPos, spawnRot);
            spawnedObjects.Add(platformNCObj);
            AddMeshCollidersIfMissing(platformNCObj);
            ApplyLighting(platformNCObj);

            // 3️⃣ platforms
            GameObject platformsObj = Instantiate(platformsPrefab, spawnPos, spawnRot);
            spawnedObjects.Add(platformsObj);
            AddMeshCollidersIfMissing(platformsObj);
            ApplyLighting(platformsObj);

            // 4️⃣ NEW: platformt
            GameObject platformTObj = Instantiate(platformTPrefab, spawnPos, spawnRot);
            spawnedObjects.Add(platformTObj);
            AddMeshCollidersIfMissing(platformTObj);
            SetupKinematic(platformTObj);
            ApplyLighting(platformTObj);

            // 5️⃣ NEW: platformCol
            //GameObject platformColObj = Instantiate(platformColPrefab, spawnPos, spawnRot);
            //spawnedObjects.Add(platformColObj);
            
            //Renderer[] renderers = platformColObj.GetComponentsInChildren<Renderer>(true);
            //foreach (Renderer r in renderers)
            //{
                //r.enabled = false;
            //}

            //AddMeshCollidersIfMissing(platformColObj);
            //ApplyLighting(platformColObj);

             // ✅ ADD THIS CHECK
            if (platformsObj.GetComponentsInChildren<Collider>().Length == 0)
            {
                BoxCollider box = platformsObj.AddComponent<BoxCollider>();
                box.size = new Vector3(10f, 1f, 10f); // adjust size if needed
                Debug.Log("Fallback BoxCollider added to platforms");
            }

            SetupKinematic(platformsObj);

            // Rigidbody setup (apply to all 4)
            SetupKinematic(platformObj);
            SetupKinematic(platformNCObj);
            SetupKinematic(platformsObj);
            SetupKinematic(platformTObj);
            //SetupKinematic(platformColObj);

            StartCoroutine(TeleportPlayerRightAboveCourse());

            // Disable all existing directional lights
            Light[] allLights = Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
            foreach (Light l in allLights)
            {
                if (l.type == LightType.Directional && l.gameObject != sunLightObject)
                {
                    l.enabled = false;
                }
            }

            // Spawn your mod sun
            SpawnSunLight();
            QualitySettings.realtimeReflectionProbes = true;
            QualitySettings.pixelLightCount = 4;

            Scoreboard scoreboard = Object.FindFirstObjectByType<Scoreboard>();

            if (scoreboard != null)
            {
                scoreboard.TurnOff();
                Debug.Log("Scoreboard turned off for Open World");
            }

            Debug.Log("Course spawned with ALL FOUR prefabs");
        }
        IEnumerator TeleportPlayerRightAboveCourse()
        {
            yield return new WaitForSeconds(0.2f);
            {
            if (playerBody == null) yield break;

            // Player spawn position: 200m right (x-axis), 5m above ice
            Vector3 newPos = Vector3.zero + Vector3.right * 200f + Vector3.up * 5f;
            playerBody.position = newPos;
            }
            
            yield return new WaitForSeconds(0.4f);
            // ✅ Force exact rotation (0,0,0)
            playerBody.rotation = Quaternion.Euler(0f, 180f, 0f);
            // Stop movement
            playerBody.linearVelocity = Vector3.zero;
            playerBody.angularVelocity = Vector3.zero;
            

            Debug.Log("Player teleported 200m right and 5m above ice");
        }
        
        IEnumerator ShowReturnMessageDelayed()
        {
            yield return new WaitForSeconds(5f);

            UIChat.Instance.AddChatMessage("Type /return to go back to ice");
            Invoke(nameof(ScrollChatToBottom), 0.01f);
        }
        IEnumerator SendCourseHintDelayed()
        {
            yield return new WaitForSeconds(30f);

            UIChat.Instance.AddChatMessage("HINT: Use Spawn Points (CTRL+Tab to set spawn, CTRL+Caps to respawn)");
            Invoke(nameof(ScrollChatToBottom), 0.01f);

            Debug.Log("Course hint message sent after 30 seconds");
        }
        void SetupKinematic(GameObject obj)
        {
            Rigidbody[] bodies = obj.GetComponentsInChildren<Rigidbody>();

            if (bodies.Length == 0)
            {
                Rigidbody rb = obj.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.useGravity = false;
            }
            else
            {
                foreach (var rb in bodies)
                {
                    rb.isKinematic = true;
                    rb.useGravity = false;
                }
            }
        }
        void SpawnSunLight()
        {
            if (sunLightObject != null) return; // already spawned

            sunLightObject = new GameObject("ModSunLight");
            Light light = sunLightObject.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1f;                 // adjust brightness
            light.shadows = LightShadows.Soft;
            light.shadowStrength = 1f;
            light.shadowBias = 0.05f;           
            light.color = new Color(1f, 0.7f, 0.3f); // strong orange

            // Place the light above all spawned prefabs (200m to the right + 20m up)
            Vector3 center = Vector3.zero + Vector3.right * 200f + Vector3.up * 20f;
            sunLightObject.transform.position = center;

            // Rotate to shine down at 45 degrees
            sunLightObject.transform.rotation = Quaternion.Euler(60f, 0f, 0f);

            // Keep it alive across scenes
            Object.DontDestroyOnLoad(sunLightObject);
            
            light.cullingMask = ~0; // affect EVERYTHING

            Debug.Log("Sun light spawned above course");
        }
        void ApplyLighting(GameObject obj)
        {
            Renderer[] renderers = obj.GetComponentsInChildren<Renderer>(true);

            Shader litShader = Shader.Find("Universal Render Pipeline/Lit");

            foreach (Renderer r in renderers)
            {
                foreach (Material mat in r.materials)
                {
                    if (mat == null) continue;

                    if (litShader != null)
                        mat.shader = litShader;

                    if (mat.HasProperty("_Surface"))
                        mat.SetFloat("_Surface", 0); // Opaque

                    if (mat.HasProperty("_EmissionColor"))
                        mat.DisableKeyword("_EMISSION");
                }

                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                r.receiveShadows = true;
                r.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.BlendProbes;
                r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbes;
            }
        }
        void ReturnToSpawn()
        {
            InitializeIfNeeded();
            if (!initialized) return;

            if (!hasCapturedOriginalSpawn)
            {
                Debug.Log("Original spawn not captured yet!");
                return;
            }

            // 🔹 Teleport to ORIGINAL spawn
            playerBody.position = originalSpawnPosition;
            playerBody.rotation = originalSpawnRotation;

            playerBody.linearVelocity = Vector3.zero;
            playerBody.angularVelocity = Vector3.zero;

            // 🔹 Clear all spawned prefabs
            ClearObjects();

            // 🔹 Destroy mod sunlight
            if (sunLightObject != null)
            {
                Destroy(sunLightObject);
                sunLightObject = null;
            }

            // 🔹 Restore original lighting
            Light[] allLights = Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
            foreach (Light l in allLights)
            {
                if (l.type == LightType.Directional)
                {
                    l.enabled = true;
                }
            }
            Scoreboard scoreboard = Object.FindFirstObjectByType<Scoreboard>();

            if (scoreboard != null)
            {
                scoreboard.TurnOn();
                Debug.Log("Scoreboard turned back on");
            }

            Debug.Log("Returned to ORIGINAL spawn, cleared objects, restored lighting");
        }
        void SetMinimapEnabled(bool enabled)
        {
            UIMinimap minimap = Object.FindFirstObjectByType<UIMinimap>();
            if (minimap == null)
            {
                Debug.Log("Minimap not found!");
                return;
            }

            if (enabled)
            {
                minimap.Show();  // ✅ proper way to enable
            }
            else
            {
                minimap.Hide();  // ✅ proper way to disable
            }
        }
    }
}

