using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>
/// How a model is animated, as its document says: everything under its AnimationList, and what else in it animation needs.
/// <see cref="ModelAnimationCompiler"/> turns this into the model's ANIM, ASEQ and AGRP blocks.
/// </summary>
/// <remarks>
/// Names are as written in the document. Disabled nodes are left out, prefabs and folders are opened up, and nodes that
/// stand for several others (gestures, postures, 2D blends made from an animation) are already replaced by those.
/// </remarks>
sealed class ModelAnimation
{
	/// <summary>The model's path, like models/citizen/citizen.vmdl.</summary>
	public string Path { get; init; } = "";

	/// <summary>
	/// The bones of the compiled model, in its order and already scaled and mirrored: those of the base model if it has
	/// one. Bones made for IK (<see cref="ModelIkChain.DriverBone"/>) are part of it. A model can have none, and only morphs.
	/// </summary>
	public AnimationSkeleton Skeleton { get; init; } = new( [], [], [] );

	/// <summary>What the model's morph controls are called, in order.</summary>
	public IReadOnlyList<string> Morphs { get; init; } = [];

	/// <summary>
	/// Loads the file of a <see cref="FileAnimation"/>. Its nodes should have the names the model's bones have. Called from
	/// several threads, once for each file.
	/// </summary>
	public Func<string, SourceScene> Load { get; init; }

	/// <summary>
	/// Moves a bone from where a file has it to where the model wants it, both as seen from the model's origin, when the
	/// document scales, mirrors or moves the whole model.
	/// </summary>
	public Func<Transform, Transform> Place { get; init; }

	/// <summary>Bones that don't follow what files do with them, by name (BoneMarkup nodes).</summary>
	public IReadOnlyList<ModelBoneMarkup> BoneMarkup { get; init; } = [];

	/// <summary>Everything that can be played, in the document's order.</summary>
	public IReadOnlyList<ModelSequence> Sequences { get; init; } = [];

	public IReadOnlyList<ModelPoseParameter> PoseParameters { get; init; } = [];

	public IReadOnlyList<ModelWeightList> WeightLists { get; init; } = [];

	/// <summary>Where motion is taken from when an animation doesn't say (the AnimationList's default root bone).</summary>
	public string DefaultRootBone { get; init; } = "";

	public IReadOnlyList<ModelIkChain> IkChains { get; init; } = [];

	/// <summary>The feet whose steps are worked out for every animation (the Foot nodes under Feet).</summary>
	public IReadOnlyList<ModelFoot> Feet { get; init; } = [];

	/// <summary>When a foot counts as standing still, unless an animation has its own (the Feet node).</summary>
	public FootTolerance FootTolerance { get; init; } = new();
}

/// <summary>Bones that keep the skeleton's position or rotation on their parent, whatever a file has.</summary>
sealed record ModelBoneMarkup( string Bone, bool IgnorePosition, bool IgnoreRotation );

/// <summary>A number the game sets to choose between animations.</summary>
/// <param name="Loop">What it wraps around at, when it's looping.</param>
sealed record ModelPoseParameter( string Name, float Min, float Max, bool IsLooping = false, float Loop = 0 );

/// <summary>How much each bone is affected by something.</summary>
/// <param name="Default">For bones that have no weight, and nothing above them has.</param>
/// <param name="MorphDefault">For morphs, or less than 0 for none.</param>
sealed record ModelWeightList( string Name, float Default, IReadOnlyList<(string Bone, float Weight)> Weights, float MorphDefault = -1, IReadOnlyList<(string Morph, float Weight)> MorphWeights = null );

/// <summary>A chain of bones that can reach for something.</summary>
/// <param name="Name">What locks call it.</param>
/// <param name="EndBone">The bone that reaches: the last joint of an IKChain, or an IKChainOld's end effector.</param>
/// <param name="DriverBone">
/// The bone that tells the engine when the chain is locked, and how far away it will be next. Null unless it's an
/// IKChainOld, for which the document makes one called _iklockdriver_ and the chain's name.
/// </param>
/// <param name="JointCount">How many joints an IKChain has. Holding it only works well with 3.</param>
sealed record ModelIkChain( string Name, string EndBone, string DriverBone = null, int JointCount = 3 );

/// <summary>A foot, by two points on its sole relative to the ankle. They're used as they are, however the model is scaled.</summary>
/// <param name="Level">Moves both up or down to where they're as high as each other when the skeleton is in its pose (autolevel).</param>
sealed record ModelFoot( string Name, string AnkleBone, Vector3 BallOffset, Vector3 HeelOffset, bool Level = true );

/// <param name="Movement">How far it can go in a frame.</param>
/// <param name="Height">How far it can be off the ground.</param>
/// <param name="Sanitize">Fixes steps so the foot never slides at either end of one.</param>
sealed record FootTolerance( float Movement = 0.6f, float Height = 2, bool Sanitize = false );

/// <summary>Something that can be played by its name.</summary>
abstract class ModelSequence
{
	public string Name { get; set; } = "";

	public bool IsLooping { get; set; }

	/// <summary>Not listed for people to pick.</summary>
	public bool IsHidden { get; set; }

	/// <summary>Already additive in its file, so it's added on top of others as it is.</summary>
	public bool IsDelta { get; set; }

	public bool IsWorldSpace { get; set; }

	public float FadeInTime { get; set; } = 0.2f;

	public float FadeOutTime { get; set; } = 0.2f;

	public string Activity { get; set; } = "";

	public int ActivityWeight { get; set; } = 1;

	/// <summary>Other activities that make this the better choice for <see cref="Activity"/>.</summary>
	public IReadOnlyList<(string Name, int Weight)> ActivityModifiers { get; set; } = [];

	/// <summary>One of the model's weight lists, or empty for every bone.</summary>
	public string WeightList { get; set; } = "";

	/// <summary>Others played on top of it.</summary>
	public IReadOnlyList<ModelLayer> Layers { get; set; } = [];

	/// <summary>Always played on top of whatever else is (it has an AutoLayer).</summary>
	public bool IsAutoLayer { get; set; }

	/// <summary>Plays by a pose parameter or by time that never stops, rather than from its start (AnimCycleOverride).</summary>
	public ModelCycle Cycle { get; set; }

	/// <summary>Chains held where they are while others are played on top (AnimIkLockLocal).</summary>
	public IReadOnlyList<ModelIkHold> IkHolds { get; set; } = [];

	/// <summary>
	/// What the game reads from the sequence, or null: the keys of RawGameKeys nodes, and "faceposer" for a FaceposerKeys.
	/// </summary>
	public Kv3ObjectValue Keys { get; set; }

	/// <summary>
	/// The folder tools show it under, or empty: that of its FaceposerFolder node, or the one it's directly in when it's an
	/// AnimFile that isn't hidden.
	/// </summary>
	public string Folder { get; set; } = "";

	/// <summary>Has something only a sequence can, so its animation goes by another name.</summary>
	internal virtual bool NeedsSequence => IsAutoLayer || Layers.Count > 0 || Cycle is not null || IkHolds.Count > 0 || !string.IsNullOrEmpty( WeightList );
}

/// <summary>Plays an animation at the place a pose parameter says, or by time that never stops if it has no name.</summary>
sealed record ModelCycle( string PoseParameter );

sealed record ModelIkHold( string Chain, float PositionWeight, float RotationWeight );

/// <summary>Another sequence played on top of one.</summary>
/// <param name="Sequence">Its name.</param>
/// <param name="Span">When it is, or null for all along.</param>
/// <param name="PoseParameter">What <paramref name="Span"/> is of when it isn't of the sequence: a pose parameter.</param>
/// <param name="Ease">Fades along a curve.</param>
/// <param name="CrossFade">Fades out what's below as it fades in.</param>
/// <param name="NoBlend">Isn't faded at all.</param>
/// <param name="LocalSpace">Blends each bone relative to its parent.</param>
sealed record ModelLayer( string Sequence, LayerSpan? Span = null, string PoseParameter = null, bool Ease = false, bool CrossFade = false, bool NoBlend = false, bool LocalSpace = false );

/// <summary>
/// Where a layer starts to fade in, is all there, starts to fade out and is gone: in frames of the sequence, or as values
/// between 0 and 1 of a pose parameter.
/// </summary>
readonly record struct LayerSpan( float Start, float Peak, float Tail, float End );

/// <summary>Other sequences mixed by one pose parameter (1DBlend) or two (2DBlend).</summary>
sealed class BlendSequence : ModelSequence
{
	public string RowParameter { get; set; } = "";

	/// <summary>Empty when there's one column.</summary>
	public string ColumnParameter { get; set; } = "";

	/// <summary>The value of the pose parameter each row is at.</summary>
	public IReadOnlyList<float> Rows { get; set; } = [];

	public IReadOnlyList<float> Columns { get; set; } = [0];

	/// <summary>The name of the sequence at a row and a column.</summary>
	public IReadOnlyList<IReadOnlyList<string>> Names { get; set; } = [];
}

/// <summary>Plays nothing, for some time: the skeleton's pose (EmptyAnim and AnimBindPose).</summary>
sealed class EmptySequence : ModelSequence
{
	public int FrameCount { get; set; } = 1;

	public int FramesPerSecond { get; set; } = 30;
}

/// <summary>An animation of the model's bones and morphs.</summary>
abstract class ModelClip : ModelSequence
{
	/// <summary>What's done to it before it's compressed, in the document's order.</summary>
	public IReadOnlyList<ClipStep> Steps { get; set; } = [];

	/// <summary>
	/// Steps are done in the order they're in. If not, everything that lines it up is done first, then its motion is taken
	/// out, then it's made to loop and additive.
	/// </summary>
	public bool OrderedSteps { get; set; }

	/// <summary>Rotations are kept exactly as they are.</summary>
	public bool DisableCompression { get; set; }

	/// <summary>Shows each frame until the next, rather than going smoothly between them.</summary>
	public bool DisableInterpolation { get; set; }

	/// <summary>Bones can get bigger and smaller.</summary>
	public bool EnableScale { get; set; }

	public IReadOnlyList<ModelEvent> Events { get; set; } = [];

	/// <summary>Bones that follow another one for a while (LocalHierarchy).</summary>
	public IReadOnlyList<ModelReparent> Reparents { get; set; } = [];

	/// <summary>When IK chains are locked in place (IKLock).</summary>
	public IReadOnlyList<ModelIkLock> IkLocks { get; set; } = [];

	/// <summary>Feet whose steps aren't worked out like the others' (FootCycleOverride).</summary>
	public IReadOnlyList<ModelFootOverride> FootOverrides { get; set; } = [];
}

/// <summary>An animation from a file.</summary>
sealed class FileAnimation : ModelClip
{
	public string File { get; set; } = "";

	/// <summary>The part of it to take. <see cref="ModelClip.EnableScale"/> says whether bones keep their scale.</summary>
	public AnimationSampling Sampling { get; set; } = new();
}

/// <summary>One frame of another animation, as it is before any steps.</summary>
sealed class FrameAnimation : ModelClip
{
	public string Animation { get; set; } = "";

	public ClipFrame Frame { get; set; }
}

/// <summary>One frame of the skeleton's pose, with morphs on.</summary>
sealed class MorphAnimation : ModelClip
{
	public IReadOnlyList<(string Morph, float Weight)> Weights { get; set; } = [];

	/// <summary>It's only for the morphs, so its sequence leaves the bones alone.</summary>
	internal override bool NeedsSequence => true;
}

/// <summary>The end of one animation fading into the start of another.</summary>
sealed class CrossfadeAnimation : ModelClip
{
	public string From { get; set; } = "";

	public string To { get; set; } = "";

	/// <summary>How many of the last frames of <see cref="From"/> are faded.</summary>
	public int FramesFromEnd { get; set; }

	/// <summary>How many of the first frames of <see cref="To"/> are faded.</summary>
	public int FramesFromStart { get; set; }

	/// <summary>Has the rest of both animations before and after.</summary>
	public bool Full { get; set; }
}

/// <summary>A frame by its number, or the first or last one.</summary>
readonly record struct ClipFrame( int Number, bool IsLast = false )
{
	public static ClipFrame First => default;

	public static ClipFrame Last => new( 0, true );

	public int In( int frameCount ) => IsLast ? frameCount - 1 : Number;
}

/// <summary>Something the game does at a frame.</summary>
/// <param name="Class">Which event it is.</param>
/// <param name="Keys">What the event has set, with defaults for what the document leaves out.</param>
sealed record ModelEvent( string Class, int Frame, Kv3Value Keys );

/// <summary>A bone that follows another one, more until the peak and less from the tail. Frames under 0 are the first or last.</summary>
sealed record ModelReparent( string Bone, string Parent, int StartFrame, int PeakFrame, int TailFrame, int EndFrame );

/// <summary>Holds an IK chain's end in place from a frame until another, then lets go of it.</summary>
sealed record ModelIkLock( string Chain, int StartFrame, int TailFrame, int EndFrame );

/// <param name="Cycles">The steps, if they're given rather than worked out.</param>
/// <param name="Inserted">Frames more steps start on.</param>
sealed record ModelFootOverride( string Foot, FootTolerance Tolerance, IReadOnlyList<FootCycle> Cycles, IReadOnlyList<int> Inserted );

/// <summary>One step of a foot, by when it stands, and when its toe and heel leave the ground and are back on it.</summary>
sealed record FootCycle( int Start, int ToeLift, int ToeLand, int HeelLift, int HeelLand );

/// <summary>Something done to an animation when the model is compiled.</summary>
abstract record ClipStep
{
	/// <summary>Done after motion is taken out, when steps aren't in order.</summary>
	internal virtual bool IsLate => false;
}

/// <summary>Moves it so a bone is where it is in another animation.</summary>
/// <param name="Bone">The first bone if empty.</param>
sealed record AlignStep( string To, string Bone, MotionAxes Axes, ClipFrame Frame, ClipFrame ToFrame ) : ClipStep;

/// <summary>Moves it. The turn is roll, pitch and yaw, in degrees.</summary>
sealed record OffsetStep( Vector3 Move, Vector3 Turn ) : ClipStep;

/// <summary>Starts it on another of its frames.</summary>
sealed record StartLoopStep( int Frame ) : ClipStep;

/// <summary>Leaves how it differs from a steady move from its first frame to its last.</summary>
sealed record LinearDeltaStep( bool Ease ) : ClipStep;

/// <summary>Takes the movement of the whole character out. Only the first one of a clip is done.</summary>
/// <param name="Motion">With no bone, it's taken from <see cref="ModelAnimation.DefaultRootBone"/>.</param>
sealed record ExtractMotionStep( MotionExtraction Motion ) : ClipStep;

/// <summary>Makes its end match its start.</summary>
sealed record SmoothLoopStep( int FramesFromStart, int FramesFromEnd ) : ClipStep
{
	internal override bool IsLate => true;
}

/// <summary>Leaves what it adds to a frame of another animation, or of itself.</summary>
/// <param name="ModelSpace">What it adds is as seen from the model rather than each bone's parent.</param>
sealed record SubtractStep( string Animation, int Frame, bool ModelSpace = false ) : ClipStep
{
	internal override bool IsLate => true;
}
