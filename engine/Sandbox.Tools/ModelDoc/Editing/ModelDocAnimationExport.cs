using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.ModelDoc.Document;

namespace Sandbox.ModelDoc.Editing;

/// <summary>Builds the animation graph source files a model's animation moves over to: its skeleton, a clip per animation and an empty graph.</summary>
public static class ModelDocAnimationExport
{
	public const string AnimationGraphMember = "animation_graph_name";
	public const string SkeletonMember = "skeleton_name";

	/// <summary>A bone of the source art, parents listed before their children.</summary>
	public readonly record struct SourceBone( string Name, string Parent );

	public sealed class SkeletonResult
	{
		public Kv3Document Document { get; init; }
		public string Error { get; init; }

		/// <summary>The model rotates or mirrors its bones, which a skeleton can't describe.</summary>
		public bool LosesModifiers { get; init; }
	}

	/// <summary>Nodes must have prefabs expanded; loadBones only runs when there are weight lists to export as bone masks.</summary>
	public static SkeletonResult CreateSkeleton( IReadOnlyList<ModelDocNode> nodes, Func<string, IReadOnlyList<SourceBone>> loadBones )
	{
		// An explicit skeleton file wins, most models get their bones from the first mesh instead
		var source = nodes.FirstOrDefault( x => x.ClassName == "SkeletonFile" );
		var losesModifiers = false;

		if ( source is null )
		{
			source = nodes.FirstOrDefault( x => x.ClassName == "RenderMeshFile" );
			losesModifiers = source is not null && ReadVector( source, "import_rotation" ).Any( x => x != 0 );
		}

		var sourceFilename = source is null ? "" : ReadString( source, "filename" );
		if ( sourceFilename.Length == 0 )
			return new SkeletonResult { Error = "This model has no source file to build a skeleton from" };

		// Model modifiers rescale the whole rig after import, so the skeleton has to be built at the same scale
		var scale = ReadDouble( source, "import_scale", 1.0 );
		foreach ( var modifier in nodes.Where( x => x.ClassName == "ModelModifier_ScaleAndMirror" ) )
		{
			scale *= ReadDouble( modifier, "scale", 1.0 );
			losesModifiers |= ReadBool( modifier, "mirror_x" ) || ReadBool( modifier, "mirror_y" ) || ReadBool( modifier, "mirror_z" ) ||
				ReadBool( modifier, "flip_bone_forward" ) || ReadBool( modifier, "swap_left_and_right_bones" );
		}

		var masks = new Kv3ArrayValue();
		var weightLists = nodes.Where( x => x.ClassName == "WeightList" && !ReadBool( x, "disabled" ) ).ToArray();
		if ( weightLists.Length > 0 )
		{
			var bones = loadBones( sourceFilename ) ?? [];
			if ( bones.Count == 0 )
				return new SkeletonResult { Error = "The source file's skeleton must be loaded before exporting bone masks" };

			foreach ( var weightList in weightLists )
			{
				var name = weightList.Name;
				if ( name.Length == 0 )
					return new SkeletonResult { Error = "Weight lists must have names before exporting bone masks" };

				var weights = GetBoneWeights( weightList, bones );
				masks.Values.Add( Object(
					("m_ID", new Kv3StringValue( name )),
					("m_primaryWeightList", Object(
						("m_boneIDs", new Kv3ArrayValue( bones.Select( x => (Kv3Value)new Kv3StringValue( x.Name ) ) )),
						("m_weights", new Kv3ArrayValue( weights.Select( x => (Kv3Value)new Kv3DoubleValue( x ) ) )) )) ) );
			}
		}

		return new SkeletonResult
		{
			LosesModifiers = losesModifiers,
			Document = Document( Object(
				("_class", new Kv3StringValue( "CSkeletonDocument" )),
				("m_sourceFilename", new Kv3StringValue( sourceFilename )),
				("m_flGlobalScale", new Kv3DoubleValue( (float)scale )),
				("m_rootBoneName", new Kv3StringValue( "" )),
				("m_bIsAttachableProp", new Kv3BooleanValue( false )),
				("m_boneMaskSetDefinitions", masks) ) )
		};
	}

	// A bone without its own weight takes its parent's; the root falls back to the list's default.
	private static float[] GetBoneWeights( ModelDocNode weightList, IReadOnlyList<SourceBone> bones )
	{
		var explicitWeights = new Dictionary<string, float>( StringComparer.Ordinal );
		if ( weightList.TryGetMember( "weights", out var value ) && ModelDocKv3Bridge.Unwrap( value ) is Kv3ArrayValue array )
		{
			foreach ( var entry in array.Values.OfType<Kv3ObjectValue>() )
			{
				if ( ReadString( entry, "bone" ) is { Length: > 0 } bone )
					explicitWeights[bone] = (float)ReadDouble( entry, "weight", 0 );
			}
		}

		var defaultWeight = (float)ReadDouble( weightList, "default_weight", 0 );
		var indices = new Dictionary<string, int>( StringComparer.Ordinal );
		var weights = new float[bones.Count];

		for ( var i = 0; i < bones.Count; i++ )
		{
			indices.TryAdd( bones[i].Name, i );

			if ( explicitWeights.TryGetValue( bones[i].Name, out var weight ) )
				weights[i] = weight;
			else if ( indices.TryGetValue( bones[i].Parent ?? "", out var parent ) && parent < i )
				weights[i] = weights[parent];
			else
				weights[i] = defaultWeight;
		}

		return weights;
	}

	/// <summary>Markup a clip can't describe is reported through warnings rather than silently dropped.</summary>
	public static Kv3Document CreateClip( IReadOnlyList<ModelDocNode> nodes, ModelDocNode animFile, string skeletonPath, ICollection<string> warnings )
	{
		var animName = animFile.Name;
		var markup = animFile.SelfAndDescendants().Skip( 1 ).ToArray();

		ModelDocNode align = null;
		ModelDocNode extract = null;
		ModelDocNode subtract = null;
		var events = new List<ModelDocNode>();

		foreach ( var node in markup )
		{
			switch ( node.ClassName )
			{
				case "AnimEvent":
					events.Add( node );
					break;
				case "AnimAlign":
					align = TakeFirst( align, node, "align", animName, warnings );
					break;
				case "ExtractMotion":
					extract = TakeFirst( extract, node, "motion extraction", animName, warnings );
					break;
				case "AnimSubtract" or "AnimSubtractModelSpace":
					subtract = TakeFirst( subtract, node, "subtract", animName, warnings );
					if ( subtract == node && node.ClassName == "AnimSubtractModelSpace" )
						warnings.Add( $"Clip \"{animName}\": model space subtract has no equivalent, treating it as a regular subtract" );
					break;
				case "AnimLinearDelta":
					warnings.Add( $"Clip \"{animName}\": linear delta has no equivalent and was dropped" );
					break;
				default:
					warnings.Add( $"Clip \"{animName}\": \"{node.ClassName}\" has no equivalent and was dropped" );
					break;
			}
		}

		var clip = Object(
			("_class", new Kv3StringValue( "CClipDocument" )),
			("m_nVersion", new Kv3IntValue( 1 )),
			("m_sourceFilename", new Kv3StringValue( ReadString( animFile, "source_filename" ) )),
			("m_animationSkeletonName", new Kv3StringValue( skeletonPath )),
			("m_nTake", new Kv3IntValue( ReadInt( animFile, "take", 0 ) )),
			("m_nStartFrame", new Kv3IntValue( ReadInt( animFile, "start_frame", -1 ) )),
			("m_nEndFrame", new Kv3IntValue( ReadInt( animFile, "end_frame", -1 ) )),
			("m_flDurationOverrideSeconds", new Kv3DoubleValue( -1 )) );

		// A subtract makes the clip additive against the named animation, whose frame is relative to its trimmed take
		var additiveType = "None";
		var additiveBase = "";
		long additiveTake = 0, additiveStart = -1, additiveEnd = -1, additiveFrame = 0;

		if ( subtract is not null )
		{
			var baseName = ReadString( subtract, "anim_name" );
			if ( baseName.Length == 0 )
			{
				warnings.Add( $"Clip \"{animName}\": subtract has no base animation, leaving the clip non additive" );
			}
			else
			{
				additiveType = "RelativeToClip";
				additiveBase = baseName;
				additiveFrame = ReadInt( subtract, "frame", 0 );

				if ( FindAnimation( nodes, baseName ) is { } baseAnim )
				{
					additiveBase = ReadString( baseAnim, "source_filename" );
					additiveTake = ReadInt( baseAnim, "take", 0 );
					additiveStart = ReadInt( baseAnim, "start_frame", -1 );
					additiveEnd = ReadInt( baseAnim, "end_frame", -1 );
				}
				else
				{
					warnings.Add( $"Clip \"{animName}\": subtract base \"{baseName}\" isn't an animation on this model, the clip won't compile" );
				}
			}
		}

		Add( clip, "m_additiveType", new Kv3StringValue( additiveType ) );
		Add( clip, "m_additiveBaseFilename", new Kv3StringValue( additiveBase ) );
		Add( clip, "m_nAdditiveBaseTake", new Kv3IntValue( additiveTake ) );
		Add( clip, "m_nAdditiveBaseStartFrame", new Kv3IntValue( additiveStart ) );
		Add( clip, "m_nAdditiveBaseEndFrame", new Kv3IntValue( additiveEnd ) );
		Add( clip, "m_nAdditiveBaseFrameIdx", new Kv3IntValue( additiveFrame ) );
		Add( clip, "m_bonesToSampleInModelSpace", new Kv3ArrayValue() );
		Add( clip, "m_secondaryAnimationSkeletonNames", new Kv3ArrayValue() );

		// The model lines each animation up against a reference pose, without it a clip stands off to one side
		var alignTo = align is null ? null : FindAnimation( nodes, ReadString( align, "align_to_anim" ) );
		if ( align is not null && alignTo is null )
			warnings.Add( $"Clip \"{animName}\": align target \"{ReadString( align, "align_to_anim" )}\" isn't an animation on this model, the clip won't be aligned" );

		Add( clip, "m_alignToClipFilename", new Kv3StringValue( alignTo is null ? "" : ReadString( alignTo, "source_filename" ) ) );

		if ( alignTo is not null )
		{
			Add( clip, "m_alignBone", new Kv3StringValue( ReadString( align, "bone" ) ) );
			Add( clip, "m_alignFrameType", new Kv3StringValue( ReadString( align, "align_frame_type", "Number" ) ) );
			Add( clip, "m_nAlignFrameIdx", new Kv3IntValue( ReadInt( align, "frame", 0 ) ) );
			Add( clip, "m_alignToFrameType", new Kv3StringValue( ReadString( align, "align_to_frame_type", "Number" ) ) );
			Add( clip, "m_nAlignToFrameIdx", new Kv3IntValue( ReadInt( align, "align_to_frame", 0 ) ) );
			foreach ( var axis in new[] { "TX", "TY", "TZ", "RX", "RY", "RZ" } )
				Add( clip, $"m_bAlign{axis}", new Kv3BooleanValue( ReadBool( align, $"align_{axis.ToLowerInvariant()}", axis is "TX" or "TY" ) ) );
		}

		// The clip compiler runs the same extraction the model compiled with
		Add( clip, "m_bExtractMotion", new Kv3BooleanValue( extract is not null ) );

		if ( extract is not null )
		{
			// A node with no root bone of its own uses the animation list's default, which the clip can't know about
			var rootBone = ReadString( extract, "root_bone_name" );
			if ( rootBone.Length == 0 && nodes.FirstOrDefault( x => x.ClassName == "AnimationList" ) is { } animationList )
				rootBone = ReadString( animationList, "default_root_bone_name" );

			Add( clip, "m_motionExtractionBone", new Kv3StringValue( rootBone ) );
			foreach ( var axis in new[] { "TX", "TY", "TZ", "RZ" } )
				Add( clip, $"m_bExtractMotion{axis}", new Kv3BooleanValue( ReadBool( extract, $"extract_{axis.ToLowerInvariant()}", axis is "TX" or "TY" ) ) );
			Add( clip, "m_bExtractMotionLinear", new Kv3BooleanValue( ReadBool( extract, "linear" ) ) );
			Add( clip, "m_bExtractMotionQuadratic", new Kv3BooleanValue( ReadBool( extract, "quadratic" ) ) );
			Add( clip, "m_motionExtractionType", new Kv3StringValue( ReadString( extract, "motion_type", "Uniform" ) ) );

			IEnumerable<long> frames = extract.TryGetMember( "motion_samples", out var samples ) && ModelDocKv3Bridge.Unwrap( samples ) is Kv3ArrayValue sampleArray
				? sampleArray.Values.Select( ModelDocKv3Bridge.Unwrap ).OfType<Kv3IntValue>().Select( x => x.Value ).Distinct().Order()
				: [];
			Add( clip, "m_motionExtractionFrames", new Kv3ArrayValue( frames.Select( x => (Kv3Value)new Kv3IntValue( x ) ) ) );
		}

		// The model's events are all named game events with a free form payload, which is what a generic event is
		var tracks = new Kv3ArrayValue();
		if ( events.Count > 0 )
		{
			tracks.Values.Add( Object(
				("m_eventClassName", new Kv3StringValue( "CGenericEvent" )),
				("m_bIsSyncTrack", new Kv3BooleanValue( false )),
				("m_bIsDisabled", new Kv3BooleanValue( false )),
				("m_events", new Kv3ArrayValue( events.Select( x => (Kv3Value)Object(
					("m_startTime", new Kv3DoubleValue( ReadInt( x, "event_frame", 0 ) )),
					("m_duration", new Kv3DoubleValue( 0 )),
					("m_name", new Kv3StringValue( ReadString( x, "event_class" ) )),
					("m_eventData", x.TryGetMember( "event_keys", out var keys ) ? keys.Clone() : new Kv3ObjectValue()) ) ) )) ) );
		}

		Add( clip, "m_eventTracks", tracks );
		return Document( clip );
	}

	/// <summary>An empty graph animating <paramref name="modelPath"/>. The graph editor fills in the nodes a new graph needs when it opens it.</summary>
	public static string CreateGraph( string modelPath, string skeletonPath ) =>
		Json.Serialize( new Dictionary<string, object>
		{
			["Version"] = 1,
			["nodes"] = Array.Empty<object>(),
			["Model"] = modelPath ?? "",
			["Skeleton"] = skeletonPath ?? "",
			["parameters"] = Array.Empty<object>(),
			["virtualParameters"] = Array.Empty<object>()
		} );

	/// <summary>The model's animation file nodes, the ones a clip is made from.</summary>
	public static IEnumerable<ModelDocNode> GetAnimations( IReadOnlyList<ModelDocNode> nodes ) =>
		nodes.Where( x => x.ClassName is "AnimFile" or "AnimFileReverse" or "GeoCacheAnimFile" );

	private static ModelDocNode FindAnimation( IReadOnlyList<ModelDocNode> nodes, string name ) =>
		string.IsNullOrEmpty( name )
			? null
			: GetAnimations( nodes ).FirstOrDefault( x => string.Equals( x.Name, name, StringComparison.OrdinalIgnoreCase ) );

	private static ModelDocNode TakeFirst( ModelDocNode current, ModelDocNode node, string kind, string animName, ICollection<string> warnings )
	{
		if ( current is null )
			return node;

		warnings.Add( $"Clip \"{animName}\": multiple {kind} nodes, using the first" );
		return current;
	}

	private static Kv3Value Read( ModelDocNode node, string name ) =>
		node.TryGetMember( name, out var value )
			? ModelDocKv3Bridge.Unwrap( value )
			: ModelDocKv3Bridge.Unwrap( node.GetDefaultMembers().FirstOrDefault( x => x.Name == name )?.Value );

	private static string ReadString( ModelDocNode node, string name, string fallback = "" ) =>
		Read( node, name ) is Kv3StringValue text ? text.Value : fallback;

	private static string ReadString( Kv3ObjectValue value, string name ) =>
		ModelDocKv3Bridge.Unwrap( value.Find( name )?.Value ) is Kv3StringValue text ? text.Value : "";

	private static bool ReadBool( ModelDocNode node, string name, bool fallback = false ) =>
		Read( node, name ) is Kv3BooleanValue value ? value.Value : fallback;

	private static long ReadInt( ModelDocNode node, string name, long fallback ) => Read( node, name ) switch
	{
		Kv3IntValue x => x.Value,
		Kv3UIntValue x => (long)x.Value,
		Kv3DoubleValue x => (long)x.Value,
		_ => fallback
	};

	private static double ReadDouble( ModelDocNode node, string name, double fallback ) => ToDouble( Read( node, name ), fallback );

	private static double ReadDouble( Kv3ObjectValue value, string name, double fallback ) =>
		ToDouble( ModelDocKv3Bridge.Unwrap( value.Find( name )?.Value ), fallback );

	private static double ToDouble( Kv3Value value, double fallback ) => value switch
	{
		Kv3DoubleValue x => x.Value,
		Kv3IntValue x => x.Value,
		Kv3UIntValue x => x.Value,
		_ => fallback
	};

	private static IEnumerable<double> ReadVector( ModelDocNode node, string name ) =>
		Read( node, name ) is Kv3ArrayValue array ? array.Values.Select( x => ToDouble( ModelDocKv3Bridge.Unwrap( x ), 0 ) ) : [];


	private static Kv3ObjectValue Object( params (string Name, Kv3Value Value)[] members ) =>
		new( members.Select( x => new Kv3Member( x.Name, x.Value ) ) );

	private static void Add( Kv3ObjectValue value, string name, Kv3Value member ) => value.Members.Add( new Kv3Member( name, member ) );

	private static Kv3Document Document( Kv3Value root ) => new( Kv3Header.Generic, root );
}
