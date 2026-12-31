// The app Eye Tracking: a VRCFaceTracking module that feeds VRCFT from the app's own eye engine through shared memory
// (contract A, Local\DreamAirEye1) and reports its state back to the app (contract B, Local\DreamAirEyeModule1).
// New code for the app. It links against VRCFaceTracking's SDK (Apache-2.0) at runtime and ships none of it.
// The logic is in ModuleCore.cs (DreamAirEyeModuleCore); this class only moves values in and out of VRCFT's types.
//
// Slots (from VRCFT 1.0.0's sandbox IPC, ReplyUpdatePacket.UpdateGlobalEyeState): the eye slot carries gaze, openness,
// pupil diameter AND UnifiedExpressions 0..11 (eye squint, eye wide, brow pinch, lowerer, inner up, outer up). So the
// module claims only the eye slot and never the expression slot; that leaves mouth/face modules (Baballonia, Babble)
// free to hold expressions. This settles the design's open question without the runtime probe.
// The eye slot goes to whichever module's Init reply reaches VRCFT first, so Initialize does nothing slow.
using Microsoft.Extensions.Logging;
using VRCFaceTracking;
using VRCFaceTracking.Core.Params.Expressions;
using VRCFaceTracking.Core.Types;
using DreamAirEye.Vrcft;
using VrcftModuleState = VRCFaceTracking.Core.Library.ModuleState;

namespace DreamAirEyeModule
{
    public sealed class DreamAirEyeModule : ExtTrackingModule
    {
        /// <summary>VRCFT's "no value" marker (0xFFFFFFFF as a float); the sandbox starts every field at it.</summary>
        const float Unset = 4.2949673E+09f;
        const int UpdateSleepMs = 3;

        DreamAirEyeModuleCore core;

        public override (bool SupportsEye, bool SupportsExpression) Supported => (true, false);

        public override (bool eyeSuccess, bool expressionSuccess) Initialize(bool eyeAvailable, bool expressionAvailable)
        {
            ModuleInformation.Name = DreamAirEyeModuleInfo.Name;
            CheckShapeIndices();
            core = new DreamAirEyeModuleCore(m => Logger.LogInformation("{Msg}", m), m => Logger.LogWarning("{Msg}", m));
            return core.Initialize(eyeAvailable, expressionAvailable);
        }

        public override void Update()
        {
            Thread.Sleep(UpdateSleepMs);
            switch (core.Step(Status == VrcftModuleState.Active, ModuleInformation.UsingEye))
            {
                case StepAction.Apply: Apply(core.Targets); break;
                case StepAction.Clear: Clear(); break;
            }
        }

        public override void Teardown()
        {
            Clear();
            core?.Dispose(); core = null;
        }

        static void Apply(EyeTargets t)
        {
            var eye = UnifiedTracking.Data.Eye;
            eye.Left.Gaze = float.IsNaN(t.LeftGazeX) ? new Vector2(Unset, Unset) : new Vector2(t.LeftGazeX, t.LeftGazeY);
            eye.Right.Gaze = float.IsNaN(t.RightGazeX) ? new Vector2(Unset, Unset) : new Vector2(t.RightGazeX, t.RightGazeY);
            eye.Left.Openness = Or(t.OpenL); eye.Right.Openness = Or(t.OpenR);
            eye.Left.PupilDiameter_MM = Or(t.PupilMmL); eye.Right.PupilDiameter_MM = Or(t.PupilMmR);
            var shapes = UnifiedTracking.Data.Shapes;
            for (int i = 0; i < EyeTargets.ShapeCount; i++) shapes[i].Weight = Or(t.Shapes[i]);
        }

        // VRCFT's unset markers: VRCFT then keeps the eyes as they were instead of taking frozen or invalid values.
        static void Clear()
        {
            var eye = UnifiedTracking.Data.Eye;
            eye.Left.Gaze = eye.Right.Gaze = new Vector2(Unset, Unset);
            eye.Left.Openness = eye.Right.Openness = Unset;
            eye.Left.PupilDiameter_MM = eye.Right.PupilDiameter_MM = Unset;
            var shapes = UnifiedTracking.Data.Shapes;
            for (int i = 0; i < EyeTargets.ShapeCount; i++) shapes[i].Weight = Unset;
        }

        static float Or(float v) => float.IsNaN(v) ? Unset : v;

        void CheckShapeIndices()
        {
            bool ok = (int)UnifiedExpressions.EyeSquintRight == EyeTargets.SquintR && (int)UnifiedExpressions.EyeSquintLeft == EyeTargets.SquintL
                && (int)UnifiedExpressions.EyeWideRight == EyeTargets.WideR && (int)UnifiedExpressions.EyeWideLeft == EyeTargets.WideL
                && (int)UnifiedExpressions.BrowPinchRight == EyeTargets.BrowPinchR && (int)UnifiedExpressions.BrowPinchLeft == EyeTargets.BrowPinchL
                && (int)UnifiedExpressions.BrowLowererRight == EyeTargets.BrowLowererR && (int)UnifiedExpressions.BrowLowererLeft == EyeTargets.BrowLowererL
                && (int)UnifiedExpressions.BrowInnerUpRight == EyeTargets.BrowInnerUpR && (int)UnifiedExpressions.BrowInnerUpLeft == EyeTargets.BrowInnerUpL
                && (int)UnifiedExpressions.BrowOuterUpRight == EyeTargets.BrowOuterUpR && (int)UnifiedExpressions.BrowOuterUpLeft == EyeTargets.BrowOuterUpL;
            if (!ok) Logger.LogError("Pimax Eye Tracker: this VRCFaceTracking numbers its eye shapes differently; update the module.");
        }
    }
}
