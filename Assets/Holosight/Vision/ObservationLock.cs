using UnityEngine;

namespace Holosight.Vision
{
    public sealed class ObservationLock
    {
        public enum State
        {
            Searching,
            Tracking,
            BriefLoss,
            Recalibrating
        }

        const float LossTime = .30f;
        const float StableTime = .095f;
        const int StableSamples = 3;

        Vector3 firstPosition, lastPosition;
        Quaternion firstRotation, lastRotation;
        float lossStarted, calibrationStarted;
        Vector3 visiblePosition;
        Quaternion visibleRotation;
        float lastVisibleTime;
        Vector3 pendingPosition;
        Quaternion pendingRotation;
        bool pendingResume;
        int samples;

        public State Status { get; private set; }

        public void Reset()
        {
            Status = State.Searching;
            samples = 0;
            pendingResume = false;
        }

        public void RequestCalibration()
        {
            Status = State.Recalibrating;
            samples = 0;
            pendingResume = false;
        }

        public bool Update(float time, bool hasPose, bool calibrationEvidence, Vector3 position, Quaternion rotation)
        {
            if (!hasPose && Status == State.BriefLoss && time - lossStarted >= LossTime)
                RequestCalibration();
            if (Status == State.Recalibrating)
            {
                if (!hasPose || !calibrationEvidence)
                {
                    samples = 0;
                    return false;
                }
                if (samples == 0 ||
                    Vector3.Distance(position, lastPosition) > .009f ||
                    Vector3.Distance(position, firstPosition) > .012f ||
                    Quaternion.Angle(rotation, lastRotation) > 8f ||
                    Quaternion.Angle(rotation, firstRotation) > 11f)
                {
                    calibrationStarted = time;
                    firstPosition = position;
                    firstRotation = rotation;
                    samples = 0;
                }
                lastPosition = position;
                lastRotation = rotation;
                if (++samples < StableSamples || time - calibrationStarted < StableTime) return false;
                samples = 0;
                return Publish(time, position, rotation);
            }

            if (hasPose)
            {
                bool shortResume = Status == State.BriefLoss && time - lossStarted < .15f;
                if (shortResume && !FollowsVisiblePose(time, position, rotation))
                {
                    bool confirmed = pendingResume && Vector3.Distance(pendingPosition, position) < .016f &&
                        Quaternion.Angle(pendingRotation, rotation) < 13f;
                    if (!confirmed)
                    {
                        pendingResume = true;
                        pendingPosition = position;
                        pendingRotation = rotation;
                        return false;
                    }
                }
                return Publish(time, position, rotation);
            }
            pendingResume = false;
            if (Status == State.Tracking)
            {
                lossStarted = time;
                Status = State.BriefLoss;
            }
            return false;
        }

        bool FollowsVisiblePose(float time, Vector3 position, Quaternion rotation)
        {
            float elapsed = Mathf.Max(.012f, time - lastVisibleTime);
            return Vector3.Distance(visiblePosition, position) <= .012f + .20f * elapsed &&
                Quaternion.Angle(visibleRotation, rotation) <= 7f + 124f * elapsed;
        }

        bool Publish(float time, Vector3 position, Quaternion rotation)
        {
            Status = State.Tracking;
            pendingResume = false;
            visiblePosition = position;
            visibleRotation = rotation;
            lastVisibleTime = time;
            return true;
        }
    }
}
