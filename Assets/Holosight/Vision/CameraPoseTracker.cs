using System.Threading.Tasks;
using Holosight.Vision.Targets;
using UnityEngine;

namespace Holosight.Vision
{
    // Deliberately has no reference to the observed prop or the scene driver.
    public sealed class CameraPoseTracker : MonoBehaviour
    {
        public enum PoseSource
        {
            None,
            RgbOnly,
            Rgbd,
            DepthHold,
            DepthPatch,
            RgbdRecovery
        }

        const int MaxDepthHoldFrames = 6;
        TrackingTargetProfile targetProfile = Hac016TargetProfile.Create();
        float ScaleToMeters => targetProfile.ScaleToMeters;

        public TrackingTargetProfile TargetProfile => targetProfile;

        public void SetTargetProfile(TrackingTargetProfile profile)
        {
            targetProfile = profile ?? Hac016TargetProfile.Create();
            shellRecovery.SetTargetProfile(targetProfile);
        }

        public Transform sensorMount, overlay;
        public TextAsset templates;
        public GameObject lockedIndicator, searchIndicator, recalibrationIndicator;

        public bool DrawOverlay = true;
        public bool UseDepthAssistance = true;
        public bool UseTemporalStabilization = true;
        public bool UseDepthOcclusionClipping = false;
        public bool SimulateDepthNoise = true;
        public float OcclusionMarginMeters = 0.010f;

        public bool HasPose { get; private set; }
        public bool NeedsRecalibration => observationLock.Status == ObservationLock.State.Recalibrating;
        public bool UsedLocalTracking { get; private set; }
        public PoseSource TrackingSource { get; private set; }
        public float Mismatch => matcher.BestMismatch;
        public float EdgeError => matcher.EdgeError;
        public int FrameNumber { get; private set; }
        public float ProcessingMilliseconds { get; private set; }
        public Vector3 EstimatedPosition { get; private set; }
        public Quaternion EstimatedRotation { get; private set; }
        public Vector3 RawEstimatedPosition { get; private set; }
        public Quaternion RawEstimatedRotation { get; private set; }
        public bool DepthAccepted { get; private set; }
        public float DepthAdjustmentMm { get; private set; }
        public int DepthInliers { get; private set; }
        public float DepthSupportRatio { get; private set; }
        public float DepthEmptyRejection { get; private set; }
        public float DepthResidualMm { get; private set; }
        public int OccludedDepthPixels { get; private set; }

        readonly JoyConImageMatcher matcher = new();
        readonly DepthPoseRefiner depthRefiner = new();
        readonly PoseStabilizer stabilizer = new();
        readonly ObservationLock observationLock = new();
        readonly VisiblePatchTracker patchTracker = new();
        readonly RgbdPoseRefiner shellRecovery = new();
        float[] recoveryRanges = System.Array.Empty<float>();
        Task<RecoverySample> pendingRecovery;
        int recoveryVersion;
        float nextRecoveryTime;

        struct RecoverySample
        {
            public RgbdTrackResult Fit;
            public Vector3 CameraPosition;
            public Quaternion CameraRotation;
            public float Time;
            public int Version;
        }
        Vector3 displayOffset, candidateOffset;
        Quaternion displayRotationOffset = Quaternion.identity;
        Quaternion candidateRotationOffset = Quaternion.identity;
        int registrationFrames;

        SimulatedRgbCamera sensor, secondary;
        IDepthSensor depthSensor;
        bool ownsDepthSensor;
        DepthOcclusionMask occlusionMask;

        float nextFrame;
        float lastFrameTime;
        bool hadLock;
        int holdFrames;
        float lastValidTime;
        bool hasTrackHistory, awaitingConfirmation;
        Vector3 pendingWorldPosition;
        Quaternion pendingWorldRotation;

        public void SetDepthSensor(IDepthSensor customSensor)
        {
            if (ownsDepthSensor)
            {
                depthSensor?.Dispose();
            }
            depthSensor = customSensor;
            ownsDepthSensor = false;
        }

        public void ResetStabilizer()
        {
            observationLock.Reset();
            ResetMotionHistory();
        }

        public void RequestRecalibration()
        {
            observationLock.RequestCalibration();
            ResetMotionHistory();
            Visibility(false);
        }

        void ResetMotionHistory()
        {
            stabilizer.Reset();
            hadLock = false;
            hasTrackHistory = awaitingConfirmation = false;
            patchTracker.Remember(default, default, default);
            recoveryVersion++;
            displayOffset = candidateOffset = Vector3.zero;
            displayRotationOffset = candidateRotationOffset = Quaternion.identity;
            registrationFrames = 0;
            holdFrames = 0;
        }

        void OnEnable()
        {
            if (!templates || !overlay || !sensorMount) return;
            matcher.Load(templates.bytes);
            depthRefiner.LoadMesh(matcher.Verifier.Vertices, matcher.Verifier.Indices);
            if (UseDepthAssistance && !shellRecovery.HasModel)
                shellRecovery.LoadCadAppearance(matcher.Verifier, ScaleToMeters);
            sensor = new SimulatedRgbCamera(sensorMount);
            secondary = new SimulatedRgbCamera(sensorMount, true);
            if (depthSensor == null)
            {
                depthSensor = new SimulatedDepthCamera(sensorMount);
                ownsDepthSensor = true;
            }
            occlusionMask = new DepthOcclusionMask(sensorMount);
            ResetStabilizer();
            nextFrame = 0;
            lastFrameTime = Time.unscaledTime;
            ClearDepthTelemetry();
            Visibility(false);
        }

        void OnDisable()
        {
            sensor?.Dispose();
            secondary?.Dispose();
            if (ownsDepthSensor)
            {
                depthSensor?.Dispose();
                depthSensor = null;
                ownsDepthSensor = false;
            }
            occlusionMask?.Dispose();
            sensor = null;
            secondary = null;
            occlusionMask = null;
            ResetStabilizer();
            ClearDepthTelemetry();
            if (overlay) Visibility(false);
        }

        void ClearDepthTelemetry()
        {
            TrackingSource = PoseSource.None;
            DepthAccepted = false;
            DepthAdjustmentMm = 0f;
            DepthInliers = 0;
            DepthSupportRatio = 0f;
            DepthEmptyRejection = 0f;
            DepthResidualMm = 0f;
            OccludedDepthPixels = 0;
        }

        void Visibility(bool found)
        {
            HasPose = found;
            overlay.gameObject.SetActive(found && DrawOverlay);
            bool showCalibration = !found && NeedsRecalibration && recalibrationIndicator;
            if (lockedIndicator) lockedIndicator.SetActive(found);
            if (searchIndicator) searchIndicator.SetActive(!found && !showCalibration);
            if (recalibrationIndicator) recalibrationIndicator.SetActive(showCalibration);
            if (!found)
            {
                occlusionMask?.Clear();
            }
        }

        public void InitializeForBatch()
        {
            if (sensor == null) OnEnable();
        }

        public void ShutdownForBatch()
        {
            OnDisable();
        }

        public void StepForBatch(float dt = 0.05f)
        {
            if (sensor == null) OnEnable();
            float now = lastFrameTime + dt;
            lastFrameTime = now;
            nextFrame = now + .045f;
            StepFrame(now, Mathf.Clamp(dt, 0.01f, 0.25f));
        }

        void LateUpdate()
        {
            if (sensor == null || Time.unscaledTime < nextFrame) return;
            float now = Time.unscaledTime;
            float dt = Mathf.Clamp(now - lastFrameTime, 0.01f, 0.25f);
            lastFrameTime = now;
            nextFrame = now + .045f;
            StepFrame(now, dt);
        }

        void StepFrame(float now, float dt)
        {

            if (depthSensor is SimulatedDepthCamera simDepth)
            {
                simDepth.SimulateNoise = SimulateDepthNoise;
            }
            depthRefiner.OcclusionMarginMeters = OcclusionMarginMeters;

            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            bool found;
            JoyConImageMatcher.Estimate pose;
            DepthPoseRefiner.DepthFitResult depthFit = default;
            PoseSource source = PoseSource.None;
            DepthFrame depthFrame = default;

            bool useDepth = UseDepthAssistance && depthSensor != null;
            if (useDepth) depthFrame = depthSensor.Capture();
            var left = sensor.Capture();
            var right = secondary.Capture();
            var priorPosition = sensorMount.InverseTransformPoint(RawEstimatedPosition);
            var priorRotation = Quaternion.Inverse(sensorMount.rotation) * RawEstimatedRotation;
            pose = default;
            bool pendingPose = false;
            bool recovered = false;
            UsedLocalTracking = hasTrackHistory && !awaitingConfirmation &&
                matcher.TrackNear(left, right, depthFrame, depthRefiner, priorPosition, priorRotation, out pose, out depthFit);
            found = UsedLocalTracking;
            if (!found)
            {
                found = useDepth
                    ? matcher.EstimatePose(left, out pose, right, depthFrame, depthRefiner, out depthFit)
                    : matcher.EstimatePose(left, out pose, right);
                if (found)
                {
                    found = ConfirmDetectorPose(pose, priorPosition, priorRotation, depthFit);
                    pendingPose = !found;
                }
                else if (useDepth && depthFrame.IsValid)
                {
                    if (TryRecoverFromShell(left, right, depthFrame, priorPosition, priorRotation, now, out pose, out depthFit))
                    {
                        found = ConfirmDetectorPose(pose, priorPosition, priorRotation, depthFit);
                        recovered = found;
                    }
                    pendingPose = !found && awaitingConfirmation;
                }
                else awaitingConfirmation = false;
            }

            if (useDepth)
            {

                if (found)
                {
                    source = recovered ? PoseSource.RgbdRecovery : PoseSource.Rgbd;
                    holdFrames = 0;
                }
                else if (!pendingPose && hadLock && holdFrames < MaxDepthHoldFrames && depthFrame.IsValid)
                {
                    depthFit = depthRefiner.RefinePriorForHold(depthFrame, priorPosition, priorRotation);
                    if (depthFit.Accepted)
                    {
                        found = true;
                        pose = new JoyConImageMatcher.Estimate
                        {
                            position = depthFit.Position,
                            rotation = depthFit.Rotation,
                            mismatch = matcher.BestMismatch
                        };
                        source = PoseSource.DepthHold;
                        if (!awaitingConfirmation && patchTracker.Ready)
                        {
                            var image = LeftView(left);
                            patchTracker.Begin();
                            var vertices = matcher.Verifier.Vertices;
                            for (int i = 0; i < vertices.Length; i += 4) patchTracker.Consider(vertices[i],Vector3.zero);
                            patchTracker.Match(image,depthFrame,Matrix4x4.TRS(pose.position,pose.rotation,Vector3.one));
                            if (patchTracker.Fit(image,pose.position,pose.rotation,out var trackedPosition,out var trackedRotation))
                            {
                                var verified = depthRefiner.RefinePriorForHold(depthFrame,trackedPosition,trackedRotation);
                                if (verified.Accepted)
                                {
                                    depthFit = verified;
                                    pose.position = verified.Position;
                                    pose.rotation = verified.Rotation;
                                    source = PoseSource.DepthPatch;
                                }
                            }
                        }
                        holdFrames = source == PoseSource.DepthPatch ? 0 : holdFrames + 1;
                    }
                    else
                    {
                        holdFrames = 0;
                    }
                }
            }
            else if (found)
            {
                source = PoseSource.RgbOnly;
            }

            bool wasRecalibrating = NeedsRecalibration;
            bool calibrationEvidence = found && source != PoseSource.DepthHold && source != PoseSource.DepthPatch &&
                Mathf.Abs(Vector3.Dot(pose.rotation * Vector3.forward, pose.position.normalized)) >= .50f;
            Vector3 candidateWorldPosition = found ? sensorMount.TransformPoint(pose.position) : Vector3.zero;
            Quaternion candidateWorldRotation = found ? sensorMount.rotation * pose.rotation : Quaternion.identity;
            bool showObservation;
            if (!UseTemporalStabilization)
            {
                showObservation = found;
                observationLock.Reset();
            }
            else
            {
                showObservation = observationLock.Update(now, found, calibrationEvidence,
                    candidateWorldPosition * ScaleToMeters, candidateWorldRotation);
                if (showObservation && wasRecalibrating) stabilizer.Reset();
                if (found && !showObservation && observationLock.Status == ObservationLock.State.BriefLoss)
                {
                    found = false;
                    source = PoseSource.None;
                    depthFit = default;
                }
            }

            ProcessingMilliseconds = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
            ++FrameNumber;

            TrackingSource = source;
            DepthAccepted = depthFit.Accepted;
            DepthAdjustmentMm = depthFit.Accepted ? depthFit.AdjustmentMeters * 1000f : 0f;
            DepthInliers = depthFit.InlierCount;
            DepthSupportRatio = depthFit.InlierRatio;
            DepthEmptyRejection = depthFit.EmptyRejectionRatio;
            DepthResidualMm = depthFit.Accepted ? depthFit.MedianResidualMeters * 1000f : 0f;

            if (found)
            {
                bool wasLocked = hadLock;
                hadLock = true;
                hasTrackHistory = true;

                lastValidTime = now;
                RawEstimatedPosition = candidateWorldPosition;
                RawEstimatedRotation = candidateWorldRotation;
                patchTracker.Remember(LeftView(left),depthFrame,new RgbdTrackResult
                {
                    // A depth hold can maintain display briefly, but cannot create new RGB tracks by itself.
                    Accepted = source == PoseSource.Rgbd || source == PoseSource.DepthPatch ||
                        source == PoseSource.RgbdRecovery,
                    Position = pose.position,
                    Rotation = pose.rotation
                });

                UpdateDisplayRegistration(left,right,depthFrame,pose,source,dt);
                if (!showObservation)
                {
                    OccludedDepthPixels = 0;
                    Visibility(false);
                    return;
                }
                var renderPosition=RawEstimatedPosition+displayOffset;
                var renderRotation=displayRotationOffset*RawEstimatedRotation;
                if (UseTemporalStabilization)
                {
                    if (!wasLocked && (recovered || !UsedLocalTracking)) stabilizer.Reset();
                    float faceDot = Mathf.Abs(Vector3.Dot(pose.rotation * Vector3.forward, pose.position.normalized));
                    bool verifiedMotion = UsedLocalTracking && source == PoseSource.Rgbd &&
                        depthFit.Accepted && depthFit.InlierRatio >= .70f && depthFit.MedianResidualMeters <= .009f &&
                        (faceDot >= .55f || matcher.EdgeError <= 2.2f);
                    stabilizer.Filter(renderPosition, renderRotation, dt, out var stablePos, out var stableRot,
                        verifiedMotion: verifiedMotion, inspection: true, scale: targetProfile.MetersToSceneScale);
                    EstimatedPosition = stablePos;
                    EstimatedRotation = stableRot;
                }
                else
                {
                    EstimatedPosition = renderPosition;
                    EstimatedRotation = renderRotation;
                }

                overlay.SetPositionAndRotation(EstimatedPosition, EstimatedRotation);
                if (UseDepthAssistance && UseDepthOcclusionClipping && depthFrame.IsValid && occlusionMask != null)
                {
                    // Fit and mask the pose that was actually published to the renderer.
                    var displayPosition = sensorMount.InverseTransformPoint(EstimatedPosition);
                    var displayRotation = Quaternion.Inverse(sensorMount.rotation) * EstimatedRotation;
                    depthRefiner.ComputePredictedRange(depthFrame, displayPosition, displayRotation);
                    OccludedDepthPixels = occlusionMask.UpdateMask(depthFrame, depthRefiner.LastPredictedRange,
                        OcclusionMarginMeters, DrawOverlay);
                }
                else
                {
                    OccludedDepthPixels = 0;
                    occlusionMask?.Clear();
                }
            }
            else
            {
                hadLock = false;
                holdFrames = 0;
                patchTracker.Remember(default,default,default);
                if (hasTrackHistory && now - lastValidTime > .20f) ResetMotionHistory();
                OccludedDepthPixels = 0;
                occlusionMask?.Clear();
            }

            Visibility(showObservation);
        }

        bool TryRecoverFromShell(Color32[] left, Color32[] right, in DepthFrame depth,
            Vector3 priorPosition, Quaternion priorRotation, float now, out JoyConImageMatcher.Estimate estimate,
            out DepthPoseRefiner.DepthFitResult depthFit)
        {
            estimate = default;
            depthFit = default;
            if (pendingRecovery != null && !pendingRecovery.IsCompleted) return false;
            if (targetProfile.ShellObserver == null) return false;
            if (!shellRecovery.HasModel) shellRecovery.LoadCadAppearance(matcher.Verifier, ScaleToMeters);
            var metricDepth = MetricDepth(depth);
            var primary = LeftView(left);
            var second = new RgbView(primary.Width, primary.Height, primary.Fx, primary.Fy,
                primary.Cx + primary.Fx * SimulatedRgbCamera.Baseline / SimulatedRgbCamera.Convergence,
                primary.Cy, Matrix4x4.Translate(Vector3.left * (SimulatedRgbCamera.Baseline * ScaleToMeters)), right);

            if (pendingRecovery != null)
            {
                var completed = pendingRecovery;
                pendingRecovery = null;
                if (completed.IsFaulted) Debug.LogException(completed.Exception);
                if (completed.Status == TaskStatus.RanToCompletion)
                {
                    var sample = completed.Result;
                    if (sample.Version == recoveryVersion && now - sample.Time <= .28f &&
                        sample.Fit.Accepted && sample.Fit.ShellSupported)
                    {
                        Vector3 position = sensorMount.InverseTransformPoint(sample.CameraPosition +
                            sample.CameraRotation * (sample.Fit.Position / ScaleToMeters));
                        Quaternion rotation = Quaternion.Inverse(sensorMount.rotation) *
                            sample.CameraRotation * sample.Fit.Rotation;
                        Vector3 metricPosition = position * ScaleToMeters;
                        var pose = Matrix4x4.TRS(metricPosition, rotation, Vector3.one);
                        float facing = Mathf.Abs(Vector3.Dot(rotation * Vector3.forward, metricPosition.normalized));
                        bool sigOk = targetProfile.FeatureRefiner == null ||
                            (targetProfile.FeatureRefiner.SignatureError(primary, pose) < .54f &&
                             targetProfile.FeatureRefiner.SignatureError(second, second.ViewFromLeft * pose) < .54f);
                        bool confirmed = now - sample.Time < .11f || (facing > .54f && sigOk);
                        if (confirmed &&
                            (targetProfile.ShellObserver.Measure(primary, metricDepth, out var current) && current.Agrees(metricPosition, rotation, targetProfile.NominalLengthMeters) ||
                             targetProfile.ShellObserver.Measure(second, metricDepth, out current) && current.Agrees(metricPosition, rotation, targetProfile.NominalLengthMeters)))
                        {
                            depthFit = depthRefiner.RefinePriorForHold(depth, position, rotation);
                            if (depthFit.Accepted)
                            {
                                estimate = new JoyConImageMatcher.Estimate
                                {
                                    position = depthFit.Position,
                                    rotation = depthFit.Rotation,
                                    mismatch = sample.Fit.ObservationCost
                                };
                                return true;
                            }
                        }
                    }
                }
            }

            if (now < nextRecoveryTime) return false;
            nextRecoveryTime = now + .085f;
            // Snapshot the capture buffers before handing pure geometry fitting to a worker.
            var savedLeft = new RgbView(primary.Width, primary.Height, primary.Fx, primary.Fy,
                primary.Cx, primary.Cy, primary.ViewFromLeft, (Color32[])left.Clone());
            var savedRight = new RgbView(second.Width, second.Height, second.Fx, second.Fy,
                second.Cx, second.Cy, second.ViewFromLeft, (Color32[])right.Clone());
            var savedDepth = new DepthFrame(metricDepth.Width, metricDepth.Height, metricDepth.Fx, metricDepth.Fy,
                metricDepth.Cx, metricDepth.Cy, metricDepth.DepthToRgb, (float[])recoveryRanges.Clone());
            Vector3 cameraPosition = sensorMount.position;
            Quaternion cameraRotation = sensorMount.rotation;
            int version = recoveryVersion;
            bool usePrior = hadLock && !awaitingConfirmation;
            pendingRecovery = Task.Run(() =>
            {
                shellRecovery.ResetTracking();
                var fit = shellRecovery.Refine6DoFWithDetector(priorPosition * ScaleToMeters, priorRotation,
                    usePrior, Vector3.zero, Quaternion.identity, false, savedLeft, savedRight, savedDepth);
                return new RecoverySample
                {
                    Fit = fit, CameraPosition = cameraPosition, CameraRotation = cameraRotation,
                    Time = now, Version = version
                };
            });
            return false;
        }

        DepthFrame MetricDepth(in DepthFrame depth)
        {
            if (recoveryRanges.Length != depth.RangeMeters.Length)
                recoveryRanges = new float[depth.RangeMeters.Length];
            for (int i = 0; i < recoveryRanges.Length; i++)
                recoveryRanges[i] = depth.RangeMeters[i] * ScaleToMeters;
            Matrix4x4 depthToRgb = depth.DepthToRgb;
            depthToRgb.m03 *= ScaleToMeters;
            depthToRgb.m13 *= ScaleToMeters;
            depthToRgb.m23 *= ScaleToMeters;
            return new DepthFrame(depth.Width, depth.Height, depth.Fx, depth.Fy, depth.Cx, depth.Cy,
                depthToRgb, recoveryRanges);
        }

        void UpdateDisplayRegistration(Color32[] left, Color32[] right, in DepthFrame depth,
            JoyConImageMatcher.Estimate pose, PoseSource source, float dt)
        {
            bool accepted=false;
            if (source==PoseSource.Rgbd || source==PoseSource.RgbOnly)
            {
                var primary=LeftView(left);
                var second=new RgbView(primary.Width,primary.Height,primary.Fx,primary.Fy,
                    primary.Cx+primary.Fx*SimulatedRgbCamera.Baseline/SimulatedRgbCamera.Convergence,
                    primary.Cy,Matrix4x4.Translate(Vector3.left*SimulatedRgbCamera.Baseline),right);
                var p=pose.position;var r=pose.rotation;
                bool registered = targetProfile.FeatureRefiner != null &&
                    targetProfile.FeatureRefiner.Refine(primary, second, targetProfile.MetersToSceneScale, ref p, ref r, out _, out _) &&
                    targetProfile.FeatureRefiner.ImageSupport >= .30f;
                if (!registered && targetProfile.ShellObserver != null && depth.IsValid &&
                    Vector3.Dot(pose.rotation * Vector3.forward, pose.position.normalized) <= -.58f)
                {
                    p = pose.position;
                    r = pose.rotation;
                    var metricSecond = new RgbView(second.Width, second.Height, second.Fx, second.Fy, second.Cx,
                        second.Cy, Matrix4x4.Translate(Vector3.left * (SimulatedRgbCamera.Baseline * ScaleToMeters)), right);
                    registered = targetProfile.ShellObserver.TryAssistRearDisplay(primary, metricSecond, MetricDepth(depth),
                        p * ScaleToMeters, ref r);
                }
                if (registered)
                {
                    var measured=depth.IsValid
                        ? depthRefiner.Refine(depth,p,r,maxAdjustmentMeters:.012f) : default;
                    if(depth.IsValid && measured.Accepted)p=measured.Position;
                    if ((!depth.IsValid || measured.Accepted) && matcher.ImprovesDisplayPose(pose.position,pose.rotation,p,r))
                    {
                        var offset=Vector3.ClampMagnitude(sensorMount.TransformVector(p-pose.position),.012f);
                        var angle=Quaternion.RotateTowards(Quaternion.identity,
                            (sensorMount.rotation*r)*Quaternion.Inverse(RawEstimatedRotation),10f);
                        registrationFrames=(Vector3.Distance(offset,candidateOffset)<.006f &&
                            Quaternion.Angle(angle,candidateRotationOffset)<4f)?registrationFrames+1:1;
                        candidateOffset=offset;candidateRotationOffset=angle;
                        accepted=true;
                    }
                }
            }
            if (!accepted) registrationFrames=0;
            float w=1f-Mathf.Exp(-(registrationFrames>=2?6f:3f)*dt);
            displayOffset=Vector3.Lerp(displayOffset,registrationFrames>=2?candidateOffset:Vector3.zero,w);
            displayRotationOffset=Quaternion.Slerp(displayRotationOffset,
                registrationFrames>=2?candidateRotationOffset:Quaternion.identity,w);
        }

        static RgbView LeftView(Color32[] pixels)
        {
            int size = JoyConImageMatcher.Size;
            float center = (size - 1) * .5f;
            float focal = JoyConImageMatcher.Focal;
            return new RgbView(size,size,focal,focal,center,center,Matrix4x4.identity,pixels);
        }

        bool ConfirmDetectorPose(JoyConImageMatcher.Estimate pose, Vector3 priorPosition, Quaternion priorRotation,
            in DepthPoseRefiner.DepthFitResult depthFit)
        {
            if (!UseTemporalStabilization || !hasTrackHistory)
            {
                awaitingConfirmation = false;
                return true;
            }
            float dist = Vector3.Distance(pose.position, priorPosition);
            float angle = Quaternion.Angle(pose.rotation, priorRotation);
            if ((dist <= .045f && angle <= 24f) ||
                (dist <= .075f && angle <= 38f && depthFit.Accepted && depthFit.InlierRatio >= .55f &&
                 depthFit.MedianResidualMeters <= .0065f && matcher.EdgeError <= 2.4f && matcher.BestMismatch <= .36f))
            {
                awaitingConfirmation = false;
                return true;
            }

            var position = sensorMount.TransformPoint(pose.position);
            var rotation = sensorMount.rotation * pose.rotation;
            if (awaitingConfirmation && Vector3.Distance(position, pendingWorldPosition) < .028f &&
                Quaternion.Angle(rotation, pendingWorldRotation) < 18f)
            {
                awaitingConfirmation = false;
                return true;
            }

            awaitingConfirmation = true;
            pendingWorldPosition = position;
            pendingWorldRotation = rotation;
            return false;
        }

        public byte[] CaptureForInspection()
        {
            var pixels = sensor.Capture();
            int n = JoyConImageMatcher.Size;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false);
            t.SetPixels32(pixels);
            t.Apply();
            var png = t.EncodeToPNG();
            Destroy(t);
            return png;
        }
    }
}
