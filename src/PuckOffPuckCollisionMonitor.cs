using System.Collections.Generic;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-side, on every puck during Puck Off: remembers the puck's
    /// velocity over the last few physics steps so a hit can report the
    /// velocity it had just BEFORE contact (the post-contact velocity is
    /// already damped by the collision).
    /// </summary>
    public sealed class PuckOffPuckCollisionMonitor : MonoBehaviour
    {
        private struct VelocitySample
        {
            public float Time;
            public Vector3 Velocity;
        }

        private const int MaxSamples = 8;
        private const float LookbackSeconds = 0.1f;

        private readonly Queue<VelocitySample> _samples = new Queue<VelocitySample>(MaxSamples);
        private Rigidbody _body;

        private void Awake()
        {
            _body = GetComponent<Rigidbody>();
        }

        private void FixedUpdate()
        {
            if (_body == null) return;
            _samples.Enqueue(new VelocitySample { Time = Time.fixedTime, Velocity = _body.linearVelocity });
            while (_samples.Count > MaxSamples) _samples.Dequeue();
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (collision == null || _body == null) return;
            // Newest sample at least LookbackSeconds old.
            Vector3 previousVelocity = _body.linearVelocity;
            float cutoff = Time.fixedTime - LookbackSeconds;
            foreach (VelocitySample s in _samples)
            {
                if (s.Time > cutoff) break;
                previousVelocity = s.Velocity;
            }
            PuckOff.HandlePuckCollision(GetComponent<Puck>(), collision.collider, previousVelocity);
        }
    }
}
