using UnityEngine;

namespace Holosight.Vision
{
    // Adapt to coherent measurement motion. A single outlier must not advance the display
    // pose or increase its filter bandwidth, even if the per-frame solver accepted it.
    public sealed class PoseStabilizer
    {
        bool initialized, pending;
        Vector3 filteredPos, lastPos, velocity, pendingPos;
        Quaternion filteredRot, lastRot, pendingRot;
        Vector3 angularVelocity, trackedVelocity;
        Vector3 previousStep, previousTurn;
        public void Reset()
        {
            initialized = false;
            pending = false;
            ClearMotion();
        }

        public void Filter(Vector3 rawPos, Quaternion rawRot, float dt, out Vector3 outPos, out Quaternion outRot,
            float imageSupport = 0f, bool verifiedMotion = false, bool inspection = false, float scale = 1f,
            float? viewingCosine = null, bool weakRotation = false, float rotationEvidence = 0f,
            Quaternion trackedTurn = default, float trackedTurnConfidence = 0f)
        {
            dt = Mathf.Clamp(dt, .005f, .25f);
            bool adaptiveRotation = viewingCosine.HasValue;
            if (!initialized)
            {
                SetPose(rawPos, rawRot);
            }
            else
            {
                float travelLimit = .018f + (velocity.magnitude + .10f) * dt;
                float turnLimit = 10f + (angularVelocity.magnitude + 80f) * dt;
                if (verifiedMotion)
                {
                    travelLimit = Mathf.Max(travelLimit, .040f);
                    turnLimit = Mathf.Max(turnLimit, 37f);
                }
                bool jump = Vector3.Distance(rawPos, lastPos) > travelLimit ||
                            (!adaptiveRotation && Quaternion.Angle(rawRot, lastRot) > turnLimit);
                if (jump)
                {
                    // A sustained jump is a genuine change or reacquisition. Require
                    // another nearby measurement before abandoning the last good pose.
                    if (pending && Vector3.Distance(rawPos, pendingPos) < .018f &&
                        Quaternion.Angle(rawRot, pendingRot) < 18f)
                    {
                        filteredPos = Vector3.MoveTowards(filteredPos, rawPos, verifiedMotion ? .045f : .026f);
                        filteredRot = Quaternion.RotateTowards(filteredRot, rawRot, verifiedMotion ? 42f : 24f);
                        lastPos = rawPos;
                        lastRot = rawRot;
                        ClearMotion();
                        pending = false;
                    }
                    else
                    {
                        pending = true;
                        pendingPos = rawPos;
                        pendingRot = rawRot;
                        previousStep = previousTurn = Vector3.zero;
                    }
                }
                else
                {
                    pending = false;
                    Vector3 step = rawPos - lastPos;
                    Vector3 move = step / dt;
                    var delta = (rawRot * Quaternion.Inverse(lastRot)).normalized;
                    delta.ToAngleAxis(out float degrees, out var axis);
                    if (degrees > 180f) degrees -= 360f;
                    Vector3 turn = Mathf.Abs(degrees) < .05f ? Vector3.zero : axis * degrees;
                    Vector3 angularMove = turn / dt;

                    velocity = Vector3.Lerp(velocity, move, Alpha(1.7f, dt));
                    if (!adaptiveRotation)
                        angularVelocity = Vector3.Lerp(angularVelocity, angularMove, Alpha(1.7f, dt));
                    float positionHz = 2.35f + 28f * velocity.magnitude + 6f * imageSupport;
                    float rotationHz = (verifiedMotion ? 2.1f : 1.70f) + (verifiedMotion ? .054f : .034f) * angularVelocity.magnitude + 3f * imageSupport;
                    if (verifiedMotion)
                    {
                        positionHz += Mathf.Clamp((move.magnitude - .10f) * 18f, 0f, 10f);
                        rotationHz += Mathf.Clamp((angularMove.magnitude - 65f) * .045f, 0f, 26f);
                    }

                    Vector3 displayBase = filteredPos;
                    Quaternion rotationBase = filteredRot;
                    if (inspection)
                    {
                        // Spend less of the previous lag when two trusted measurements agree on the motion.
                        // Even without full texture verification, coherent turns advance smoothly while opposing jitter is damped.
                        float along = ConsistentStep(step, previousStep, .0012f * scale);
                        float swing = ConsistentStep(turn, previousTurn, verifiedMotion ? .95f : 1.2f);
                        displayBase = Vector3.MoveTowards(displayBase, rawPos, (verifiedMotion ? .90f : .65f) * along);
                        if (!adaptiveRotation)
                            rotationBase = Quaternion.RotateTowards(rotationBase, rawRot, (verifiedMotion ? .90f : .55f) * swing);
                    }
                    Quaternion nextRotation = adaptiveRotation
                        ? PredictRotation(rawRot, turn, dt, viewingCosine.GetValueOrDefault(), weakRotation, rotationEvidence,
                            trackedTurn, trackedTurnConfidence)
                        : Quaternion.Slerp(rotationBase, rawRot, Alpha(rotationHz, dt));
                    Apply(Vector3.Lerp(displayBase, rawPos, Alpha(positionHz, dt)), nextRotation, dt, verifiedMotion);
                    previousStep = step;
                    previousTurn = turn;
                    lastPos = rawPos;
                    lastRot = rawRot;
                }
            }

            outPos = filteredPos;
            outRot = filteredRot;
        }

        Quaternion PredictRotation(Quaternion measurement, Vector3 observedTurn, float dt,
            float viewingCosine, bool weakRotation, float rotationEvidence, Quaternion trackedTurn, float trackedTurnConfidence)
        {
            float weak = 1f - Mathf.InverseLerp(.28f, .65f, viewingCosine);
            float front = Mathf.InverseLerp(.10f, .75f, viewingCosine);
            angularVelocity *= Mathf.Pow(.85f, dt / .05f);
            float frontSpeed = angularVelocity.magnitude;
            Quaternion frontPrediction = Quaternion.AngleAxis(frontSpeed * dt, angularVelocity.normalized) * filteredRot;
            Vector3 correction = Vector3.ClampMagnitude(ToRotationVector(measurement * Quaternion.Inverse(frontPrediction)), 11f);
            Vector3 lateral = correction - Vector3.Project(correction, angularVelocity);
            correction -= lateral * (.62f * Mathf.Clamp01(frontSpeed / 36f));
            float frontGain = Mathf.Min(.95f, .63f + .20f * front + .0025f * frontSpeed);
            if (weakRotation) frontGain *= .70f;
            frontGain = 1f - Mathf.Pow(1f - frontGain, dt / .05f);
            angularVelocity += correction * (.19f / .05f) * (1f - weak);
            Quaternion frontResult = FromRotationVector(frontGain * correction) * frontPrediction;

            Vector3 opticalTurn = trackedTurnConfidence > 0f ? ToRotationVector(trackedTurn) : Vector3.zero;
            Vector3 opticalRate = opticalTurn / dt;
            Vector3 previousRate = trackedVelocity;
            float direction = Vector3.Dot(opticalRate.normalized, previousRate.normalized);
            float confirmation = Mathf.InverseLerp(0f, .60f, direction);
            trackedVelocity = Vector3.Lerp(trackedVelocity, opticalRate, Alpha(3.2f, dt));
            Vector3 gap = ToRotationVector(measurement * Quaternion.Inverse(filteredRot));
            // Motion is moved only along a recently confirmed optical axis. The signed
            // distance remaining on that axis bounds the step.
            Vector3 travelAxis = trackedVelocity.normalized;
            float remaining = Mathf.Max(0f, Vector3.Dot(gap, travelAxis));
            float speed = trackedVelocity.magnitude;
            float moving = Mathf.InverseLerp(.18f, .78f, opticalTurn.magnitude)
                * Mathf.InverseLerp(.04f, .14f, observedTurn.magnitude);
            float credible = trackedTurnConfidence * moving * confirmation;
            float travel = Mathf.Min(remaining, 1.48f * credible * speed * dt);
            Quaternion prediction = FromRotationVector(travel * travelAxis) * filteredRot;
            Vector3 residual = ToRotationVector(measurement * Quaternion.Inverse(prediction));
            float fast = credible * Mathf.InverseLerp(28f, 92f, speed);
            Vector3 along = Vector3.Project(residual, travelAxis);
            Vector3 across = residual - along;
            float cutoff = .84f + .28f * rotationEvidence;
            float smallGain = 1f - Mathf.Exp(-2f * Mathf.PI * cutoff * dt);
            float alignedGain = Mathf.Lerp(smallGain, .90f, fast);
            float lateralGain = Mathf.Lerp(smallGain, .52f, fast);
            // A limited phase correction is driven only by the paired image motion.
            // Small, reversing and unverified increments have no feed-forward term.
            float phaseCorrection = Mathf.Min(1.15f, fast * .34f * speed * dt);
            across -= Vector3.ClampMagnitude(across, .22f * (1f - fast));
            residual = alignedGain * along + lateralGain * across + phaseCorrection * travelAxis;
            Quaternion stable = FromRotationVector(residual) * prediction;
            return Quaternion.Slerp(frontResult, stable, weak);
        }

        static Quaternion FromRotationVector(Vector3 turn) =>
            turn.sqrMagnitude > .000001f ? Quaternion.AngleAxis(turn.magnitude, turn.normalized) : Quaternion.identity;

        void Apply(Vector3 position, Quaternion rotation, float dt, bool verifiedMotion)
        {
            filteredPos = Vector3.MoveTowards(filteredPos, position, (verifiedMotion ? .95f : .42f) * dt);
            filteredRot = Quaternion.RotateTowards(filteredRot, rotation, (verifiedMotion ? 820f : 300f) * dt);
        }

        void SetPose(Vector3 position, Quaternion rotation)
        {
            initialized = true;
            pending = false;
            lastPos = filteredPos = position;
            lastRot = filteredRot = rotation;
            ClearMotion();
        }

        void ClearMotion()
        {
            velocity = angularVelocity = trackedVelocity = previousStep = previousTurn = Vector3.zero;
        }

        static Vector3 ToRotationVector(Quaternion rotation)
        {
            rotation.ToAngleAxis(out float degrees, out Vector3 axis);
            if (degrees > 180f) degrees -= 360f;
            return axis * degrees;
        }

        static float ConsistentStep(Vector3 current, Vector3 previous, float minimum)
        {
            float a = current.magnitude, b = previous.magnitude;
            if (a < minimum || b < minimum || a > 2.5f * b || b > 2.5f * a) return 0f;
            return Vector3.Dot(current, previous) > .72f * a * b ? Mathf.Min(a, b) : 0f;
        }

        static float Alpha(float cutoff, float dt)
        {
            float x = 2f * Mathf.PI * cutoff * dt;
            return x / (1f + x);
        }
    }
}
