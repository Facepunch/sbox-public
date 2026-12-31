using Sandbox.AssetCompiler.Resources;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>
/// Compiles .anim: part of a model file's animation for one skeleton, lined up, looped and made additive as the clip says,
/// with its events and the movement taken out of it.
/// </summary>
sealed class ClipCompiler : TypeCompiler
{
	public override string Identifier => "CompileAnimClip";

	public override string Extension => "anim";

	public override IReadOnlyList<(string Name, uint Version)> Versions { get; } = [("Animation Clip Compiler Version", 13)];

	public override void Compile( CompileContext context )
	{
		var clip = Kv3TextSerializer.Parse( context.ReadSourceText() ).Root;
		var reference = ResourceReference.Read( context, clip.Get( "m_animationSkeletonName" ) );
		if ( string.IsNullOrEmpty( reference.Name ) ) throw new CompileException( "The clip doesn't say what skeleton it's for (m_animationSkeletonName)" );

		// Only a skeleton that's here without its source is read compiled
		if ( context.Describing )
		{
			if ( context.Resolve( reference.Name ) is null ) context.AddCompiledRead( reference.Name );
			return;
		}

		new Clip( context, clip, reference ).Compile();
	}

	enum Additive
	{
		None,
		RelativeToSkeleton,
		RelativeToFrame,
		RelativeToClip,
	}

	/// <summary>One clip being compiled.</summary>
	sealed class Clip
	{
		readonly CompileContext context;
		readonly Kv3Value document;
		readonly ResourceReference reference;
		readonly SkeletonDocument made;
		readonly AnimationSkeleton skeleton;
		readonly string[] channels;
		readonly float scale;

		public Clip( CompileContext context, Kv3Value document, ResourceReference reference )
		{
			this.context = context;
			this.document = document;
			this.reference = reference;
			made = SkeletonDocument.Load( context, reference.Name );
			channels = [.. made.Channels.SelectMany( x => x.Channels )];
			scale = made.Scale * document.GetFloat( "m_flImportScale", 1 );
			if ( !(float.IsFinite( scale ) && scale > 0) ) throw new CompileException( $"The clip would be scaled by {scale}, which has to be more than 0" );
			skeleton = made.SyntheticRoot ? WithoutRoot( made.Skeleton ) : made.Skeleton;
		}

		/// <summary>
		/// A root that was made up isn't in any source, and motion has to come out of the real ones under it, so everything
		/// is done without it.
		/// </summary>
		static AnimationSkeleton WithoutRoot( AnimationSkeleton skeleton ) =>
			new( [.. skeleton.Names.Skip( 1 )], [.. skeleton.Parents.Skip( 1 ).Select( x => x - 1 )], [.. skeleton.Pose.Skip( 1 )] );

		public void Compile()
		{
			var tracks = document.Has( "m_morphFrameWeights" ) ? MorphFrame() : Load( Required( "m_sourceFilename", "The clip doesn't say what file its animation is in" ), new AnimationSampling
			{
				StartFrame = document.GetInt( "m_nStartFrame", -1 ),
				EndFrame = document.GetInt( "m_nEndFrame", -1 ),
				Take = document.GetInt( "m_nTake" ),
				Reverse = document.GetBool( "m_bReverse" ),
				FramesPerSecond = FrameRate(),
			} );
			var frames = tracks.FrameCount;
			if ( !document.Has( "m_morphFrameWeights" ) && tracks.HasBone.Count( x => !x ) is > 0 and var missing )
				context.Warning( $"{missing} of the skeleton's {skeleton.Count} bones aren't in the animation, so they keep the skeleton's pose" );

			var alignTo = LoadAlignment();
			Align( tracks, alignTo, FrameOf( "m_alignFrameType", "m_nAlignFrameIdx", frames ) );
			Offset( tracks, "m_preExtractionTranslation", "m_preExtractionRotation" );
			var moves = document.GetBool( "m_bExtractMotion" ) ? MotionExtractor.Extract( tracks, Extraction(), x => context.Warning( x ) ) : [];
			Offset( tracks, "m_postExtractionTranslation", "m_postExtractionRotation" );
			Loop( tracks );

			var additive = document.GetEnum( "m_additiveType", Additive.None );
			var isLinearDelta = document.GetBool( "m_bLinearDelta" );
			if ( isLinearDelta )
			{
				if ( additive != Additive.None ) throw new CompileException( "The clip can't be additive to something and a linear delta at once" );
				tracks.SubtractSteadyMotion( document.GetBool( "m_bLinearDeltaSpline" ) );

				// Nothing added to it leaves a bone its size
				foreach ( var track in tracks.Bones )
				{
					for ( var i = 0; i < track.Length; i++ ) track[i].Scale -= 1;
				}
			}
			if ( additive != Additive.None ) MakeAdditive( tracks, additive, alignTo );
			if ( tracks.Channels.Any( x => x.Any( y => !float.IsFinite( y ) ) ) ) throw new CompileException( "A morph is animated to something that isn't a number" );

			var duration = frames > 1 ? (frames - 1) / (tracks.FramesPerSecond > 0 ? tracks.FramesPerSecond : 30) : 0;
			if ( frames > 1 && document.GetFloat( "m_flDurationOverrideSeconds", -1 ) is > 0 and var given ) duration = given;

			var data = new Kv3ObjectValue
			{
				{ "m_skeleton", reference.ToKv3() },
				{ "m_nNumFrames", frames },
				{ "m_flDuration", duration },
				{ "m_bIsAdditive", isLinearDelta || additive != Additive.None },
				{ "m_bDisableInterpolation", document.GetBool( "m_bDisableInterpolation" ) },
			};
			ClipCompression.WritePose( data, WithSyntheticRoot( tracks, isLinearDelta || additive != Additive.None ) );
			WriteRootMotion( data, moves, frames, duration );
			WriteModelSpaceBones( data );
			ClipEvents.Write( context, data, document, frames );

			var sets = new Kv3ArrayValue();
			var next = 0;
			foreach ( var set in made.Channels )
			{
				sets.Add( ClipCompression.Channels( set.Id, tracks.Channels.AsSpan( next, set.Channels.Count ) ) );
				next += set.Channels.Count;
			}
			data.Add( "m_floatChannelData", sets );
			data.Add( "m_secondaryAnimations", Kv3Format.List( document.GetArray( "m_secondaryAnimations" ), x => ResourceReference.Read( context, x ).ToKv3() ) );
			context.WriteData( GenericDataCompiler.FixReferences( data ) );
		}

		string Required( string name, string problem ) => document.GetString( name ) is { Length: > 0 } value ? value : throw new CompileException( $"{problem} ({name})" );

		float FrameRate()
		{
			var rate = document.GetFloat( "m_flImportFrameRate", -1 );
			if ( rate == -1 ) return 0;
			return float.IsFinite( rate ) && rate > 0 ? rate : throw new CompileException( $"The clip's frame rate is {rate}. It has to be more than 0, or -1 for the file's" );
		}

		AnimationTracks Load( string file, AnimationSampling sampling ) =>
			AnimationTracks.Sample( SourceFile.Load( context, file ), skeleton, channels, sampling with { Scale = scale } );

		/// <summary>One frame of the skeleton's pose with some morphs on.</summary>
		AnimationTracks MorphFrame()
		{
			if ( document.Get( "m_morphFrameWeights" ).Untyped() is not Kv3ArrayValue weights ) throw new CompileException( "m_morphFrameWeights has to be a list" );

			var tracks = new AnimationTracks( skeleton, channels, 1 );
			foreach ( var weight in weights.Values )
			{
				var morph = weight.GetString( "morph" );
				var value = weight.GetFloat( "weight", float.NaN );
				if ( !channels.Contains( morph, StringComparer.OrdinalIgnoreCase ) ) throw new CompileException( $"The skeleton has no float channel for the morph \"{morph}\"" );
				if ( !float.IsFinite( value ) ) throw new CompileException( $"The morph \"{morph}\" has no weight, or one that isn't a number" );
				for ( var i = 0; i < channels.Length; i++ )
				{
					if ( channels[i].Equals( morph, StringComparison.OrdinalIgnoreCase ) ) tracks.Channels[i][0] = value;
				}
			}
			return tracks;
		}

		AnimationTracks LoadAlignment() => document.GetString( "m_alignToClipFilename" ) is { Length: > 0 } file
			? Load( file, new AnimationSampling { Take = document.GetInt( "m_nAlignToTake" ) } ) : null;

		int FrameOf( string type, string number, int count ) => document.GetString( type ).ToLowerInvariant() switch
		{
			"firstframe" => 0,
			"lastframe" => count - 1,
			_ => document.GetInt( number ),
		};

		void Align( AnimationTracks tracks, AnimationTracks to, int frame )
		{
			if ( to is null ) return;
			var name = document.GetString( "m_alignBone" );
			var bone = name.Length == 0 ? 0 : skeleton.Find( name );
			if ( bone < 0 )
			{
				context.Warning( $"The clip isn't aligned, because its bone for that, \"{name}\", isn't in the skeleton" );
				return;
			}
			tracks.AlignTo( to, bone, frame, FrameOf( "m_alignToFrameType", "m_nAlignToFrameIdx", to.FrameCount ),
				Axes( "m_bAlignTX", "m_bAlignTY", "m_bAlignTZ", "m_bAlignRX", "m_bAlignRY", "m_bAlignRZ" ) );
		}

		/// <summary>Along the ground unless the clip says otherwise.</summary>
		MotionAxes Axes( params ReadOnlySpan<string> names )
		{
			var axes = MotionAxes.None;
			for ( var i = 0; i < names.Length; i++ )
			{
				if ( names[i] is not null && document.GetBool( names[i], i < 2 ) ) axes |= (MotionAxes)(1 << i);
			}
			return axes;
		}

		MotionExtraction Extraction() => new()
		{
			Bone = document.GetString( "m_motionExtractionBone" ),
			Axes = Axes( "m_bExtractMotionTX", "m_bExtractMotionTY", "m_bExtractMotionTZ", null, null, "m_bExtractMotionRZ" ),
			Linear = document.GetBool( "m_bExtractMotionLinear" ),
			Quadratic = document.GetBool( "m_bExtractMotionQuadratic" ),
			Frames = document.GetString( "m_motionExtractionType" ).ToLowerInvariant() switch
			{
				"single" => [0],
				"specified" => [.. document.GetArray( "m_motionExtractionFrames" ).Select( x => (int)x.AsInteger() )],
				_ => null,
			},
		};

		void Offset( AnimationTracks tracks, string translation, string rotation )
		{
			Vector3 Read( string name )
			{
				if ( !document.Has( name ) ) return default;
				var value = document.GetVector3( name );
				if ( document.GetArray( name ).Count != 3 || !float.IsFinite( value.x + value.y + value.z ) ) throw new CompileException( $"{name} has to be three numbers" );
				return value;
			}

			var (move, turn) = (Read( translation ), Read( rotation ));
			if ( move != Vector3.Zero || turn != Vector3.Zero ) tracks.MoveRoots( new BoneTransform( move, BoneMath.FromEuler( turn * (MathF.PI / 180) ) ) );
		}

		void Loop( AnimationTracks tracks )
		{
			if ( document.GetBool( "m_bSmoothLoop" ) )
			{
				var (fromStart, fromEnd) = (document.GetInt( "m_nSmoothLoopFramesFromStart", 10 ), document.GetInt( "m_nSmoothLoopFramesFromEnd", 10 ));
				if ( fromStart < 0 || fromEnd < 0 ) throw new CompileException( $"The loop can't be smoothed over {fromStart} frames from its start and {fromEnd} from its end" );
				tracks.SmoothLoop( fromStart, fromEnd );
			}

			var start = document.GetInt( "m_nStartLoopFrame" );
			if ( start < 0 || start >= tracks.FrameCount ) throw new CompileException( $"The loop can't start at frame {start}, because the clip has {tracks.FrameCount}" );
			if ( start > 0 ) tracks.StartLoopAt( start );
		}

		/// <summary>Leaves what the clip adds to a pose: the skeleton's, one of its own frames, or one of another animation's.</summary>
		void MakeAdditive( AnimationTracks tracks, Additive type, AnimationTracks alignTo )
		{
			var from = tracks;
			var frame = document.GetInt( "m_nAdditiveBaseFrameIdx" );
			if ( type == Additive.RelativeToSkeleton ) (from, frame) = (new AnimationTracks( skeleton, channels, 1 ), 0);
			else if ( type == Additive.RelativeToClip )
			{
				from = Load( Required( "m_additiveBaseFilename", "The clip doesn't say what animation it's additive to" ), new AnimationSampling
				{
					StartFrame = document.GetInt( "m_nAdditiveBaseStartFrame", -1 ),
					EndFrame = document.GetInt( "m_nAdditiveBaseEndFrame", -1 ),
					Take = document.GetInt( "m_nAdditiveBaseTake" ),
				} );

				// In the same place as the clip. The frame that says to align is one of the clip's, so here it's the first
				Align( from, alignTo, 0 );
				Offset( from, "m_preExtractionTranslation", "m_preExtractionRotation" );
				Offset( from, "m_postExtractionTranslation", "m_postExtractionRotation" );
			}
			frame = Math.Clamp( frame, 0, from.FrameCount - 1 );

			var pose = from.Bones.Select( x => x[frame] ).ToArray();
			var values = from.Channels.Select( x => x[frame] ).ToArray();
			tracks.SubtractPose( pose, values, document.GetBool( "m_bAdditiveModelSpace" ) );
		}

		BoneTransform[][] WithSyntheticRoot( AnimationTracks tracks, bool isDelta )
		{
			if ( !made.SyntheticRoot ) return tracks.Bones;
			var root = new BoneTransform[tracks.FrameCount];
			root.AsSpan().Fill( isDelta ? BoneTransform.Identity with { Scale = 0 } : made.Skeleton.Pose[0] );
			return [root, .. tracks.Bones];
		}

		/// <summary>Where the character goes: a transform for each frame, or one when it stays put.</summary>
		static void WriteRootMotion( Kv3ObjectValue data, List<MotionSegment> moves, int frames, float duration )
		{
			var path = new BoneTransform[moves.Count > 0 ? frames : 1];
			path[0] = BoneTransform.Identity;
			var isMoving = false;
			for ( var i = 1; i < path.Length; i++ )
			{
				var (position, yaw) = MotionExtractor.At( moves, i );
				path[i] = new( position, BoneMath.FromEuler( new( 0, 0, yaw * (MathF.PI / 180) ) ) );
				isMoving |= MathF.Max( MathF.Abs( position.x ), MathF.Max( MathF.Abs( position.y ), MathF.Abs( position.z ) ) ) > 1e-5f
					|| MathF.Abs( path[i].Rotation.Z ) > 1e-5f;
			}
			if ( !isMoving ) path = [BoneTransform.Identity];

			var (distance, turned) = (0f, 0f);
			for ( var i = 1; i < path.Length; i++ )
			{
				distance += (path[i].Position - path[i - 1].Position).Length;
				var turn = System.Numerics.Quaternion.Conjugate( path[i - 1].Rotation ) * path[i].Rotation;
				turned += 2 * MathF.Acos( MathF.Min( MathF.Abs( turn.W ), 1 ) );
			}

			data.Add( "m_rootMotion", new Kv3ObjectValue
			{
				{ "m_transforms", Kv3Format.List( path, x => x.ToKv3() ) },
				{ "m_nNumFrames", frames },
				{ "m_flAverageLinearVelocity", duration > 0 ? distance / duration : 0 },
				{ "m_flAverageAngularVelocityRadians", duration > 0 ? turned / duration : 0 },
				{ "m_totalDelta", path[^1].ToKv3() },
			} );
		}

		/// <summary>Bones to blend where they end up, rather than relative to their parents, and all that takes to work out.</summary>
		void WriteModelSpaceBones( Kv3ObjectValue data )
		{
			var parents = made.Skeleton.Parents;
			var chain = new List<int>();
			var wanted = new List<int>();
			foreach ( var name in document.GetArray( "m_bonesToSampleInModelSpace" ).Select( x => x.AsString() ) )
			{
				var bone = made.Skeleton.Find( name );
				if ( bone < 0 )
				{
					context.Warning( $"The bone to sample in model space, \"{name}\", isn't in the skeleton" );
					continue;
				}
				wanted.Add( bone );
				for ( ; bone >= 0; bone = parents[bone] )
				{
					if ( !chain.Contains( bone ) ) chain.Add( bone );
				}
			}

			data.Add( "m_modelSpaceSamplingChain", Kv3Format.List( chain, x => new Kv3ObjectValue
			{
				{ "m_nBoneIdx", x },
				{ "m_nParentBoneIdx", parents[x] },
				{ "m_nParentChainLinkIdx", chain.IndexOf( parents[x] ) },
			} ) );
			data.Add( "m_modelSpaceBoneSamplingIndices", Kv3Format.List( wanted, x => x ) );
		}
	}
}
