using UnityEngine;

namespace MyPuckMod
{
    public class MovingTarget : MonoBehaviour
    {
        public Rigidbody playerBody;
        public PuckAttackBehaviour mod;
        // Network id assigned by SpawnTarget.  Broadcasts a CMM PropMove with
        // this id whenever Respawn fires so remote clients can locate the
        // matching visual copy and follow it.  Zero = not networked.
        public ushort propId;
        private bool clampEnabled = true;

        void OnCollisionEnter(Collision collision)
        {
            if (collision.rigidbody != null && collision.rigidbody == playerBody)
                return;

            if (collision.gameObject.name.ToLower().Contains("puck"))
            {
                // Route the post-hit puck respawn through PerPlayerConfigManager
                // keyed on the SHOOTER, not the controller's bookmarked puck.
                // The old path (mod.SpawnPuckInFront()) operated on whatever
                // puck Object.Find landed on first — on a dedicated server
                // with multiple players that's an unrelated puck.
                //
                // Resolve owner from the collision's Puck component, then
                // call PerPlayerConfigManager.SpawnInFront(owner) which uses
                // the owner's PlayerBody as the reference frame.  Fall back
                // to the legacy path if we can't identify the shooter (e.g.
                // a vanilla puck somehow reached the target).
                var puckComp = collision.gameObject.GetComponentInParent<Puck>();
                Player owner = PerPlayerConfigManager.TryGetOwnerOfPuck(puckComp);
                if (owner != null)
                {
                    // overStick=false: this runs server-side and the server's
                    // local OWPKeybindManager.Config is meaningless on dedicated
                    // servers (and not the shooter's preference even on a host).
                    // Default to the rink-spawn behavior; players who want
                    // stick-spawn can use /owp_spawn stick instead.
                    PerPlayerConfigManager.SpawnInFront(owner, overStick: false);
                }
                else
                    mod.SpawnPuckInFront();
                Respawn();
            }
        }

        Vector3 ClampToRink(Vector3 pos)
        {
            if (!clampEnabled)
                return pos;

            // Region in which clamping is enforced (only when player is inside the rink area)
            float regionMinX = -25f;
            float regionMaxX = 25f;
            float regionMinZ = -50f;
            float regionMaxZ = 50f;

            if (playerBody != null)
            {
                Vector3 playerPos = playerBody.position;
                if (playerPos.x < regionMinX || playerPos.x > regionMaxX ||
                    playerPos.z < regionMinZ || playerPos.z > regionMaxZ)
                {
                    return pos;
                }
            }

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

            if (Physics.Raycast(spawnPos + Vector3.up * 5f, Vector3.down, out RaycastHit hit, 20f))
                spawnPos.y = hit.point.y + 0.05f;
            else
                spawnPos.y = 0.05f;

            spawnPos = ClampToRink(spawnPos);

            transform.position = spawnPos;

            // Replicate the teleport to every remote client so their visual
            // copy follows.  Server-only no-op if we have no remote clients
            // (BroadcastPropMove guards that internally).
            if (propId != 0)
                Net.OpenWorldNetworkSync.BroadcastPropMove(propId, transform.position, transform.rotation);
        }

        void Update()
        {
            if (playerBody == null) return;

            float distance = Vector3.Distance(transform.position, playerBody.position);

            if (distance > 25f)
                Respawn();
        }
    }
}
