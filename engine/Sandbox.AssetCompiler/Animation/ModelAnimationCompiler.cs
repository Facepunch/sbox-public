using System.Collections.Concurrent;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>What the engine loads a model's animation from, each a block of the compiled model.</summary>
/// <param name="Animations">ANIM: every bone and morph at every frame.</param>
/// <param name="Sequences">ASEQ: what can be played, and what it's made of. Null if nothing can.</param>
/// <param name="Group">AGRP: what the animations are of.</param>
sealed record ModelAnimationBlocks( Kv3ObjectValue Animations, Kv3ObjectValue Sequences, Kv3ObjectValue Group )
{
	/// <summary>
	/// Adds the blocks to a model that has its blocks first (<see cref="CompileContext.BlocksFirst"/>), and returns the
	/// "embedded_animation" of its CTRL block, which says where they are.
	/// </summary>
	public Kv3ObjectValue Write( CompileContext context )
	{
		var animations = context.WriteBlock( "ANIM", Animations );
		var sequences = Sequences is null ? -1 : context.WriteBlock( "ASEQ", Sequences );
		return new() { { "group_data_block", context.WriteBlock( "AGRP", Group ) }, { "anim_data_block", animations }, { "seqgroup_data_block", sequences } };
	}
}

/// <summary>Compiles how a model is animated.</summary>
static class ModelAnimationCompiler
{
	/// <summary>
	/// Reads every file the animations are from, does what the document says to them, and packs them for the engine. Null if
	/// there's nothing to play, when a model has none of the blocks, or after reporting what's wrong.
	/// </summary>
	public static ModelAnimationBlocks Compile( CompileContext context, ModelAnimation model )
	{
		if ( model.Sequences.Count == 0 ) return null;
		return new Build( context, model ).Compile();
	}

	sealed class Build( CompileContext context, ModelAnimation model )
	{
		readonly List<ModelClipBuild> clips = [];
		readonly Dictionary<string, ModelClipBuild> byName = new( StringComparer.OrdinalIgnoreCase );
		readonly ModelChannels channels = new( model.Skeleton, model.Morphs );
		readonly List<string> withoutMorphs = [];
		bool failed;

		public ModelAnimationBlocks Compile()
		{
			AddClips();
			if ( !failed ) Load();
			if ( failed ) return null;

			// Models share these poses, so one without a face has them too
			if ( withoutMorphs.Count > 0 && model.Morphs.Count > 0 ) context.Warning( $"The model has none of the morphs that these set: {string.Join( ", ", withoutMorphs )}" );

			foreach ( var level in InOrder() )
			{
				context.Token.ThrowIfCancellationRequested();
				Parallel.ForEach( Partitioner.Create( level, EnumerablePartitionerOptions.NoBuffering ), x =>
				{
					x.Process( model, Find );
					x.Pack( channels );
				} );
			}
			Report();
			if ( failed ) return null;

			return new( WriteAnimations(), SequenceGroup.Write( context, model, clips ), WriteGroup() );
		}

		void Error( string message, ModelSequence node )
		{
			failed = true;
			context.Error( message, node.Name );
		}

		ModelClipBuild Find( string name ) => byName.GetValueOrDefault( name ?? "" );

		/// <summary>
		/// Names every clip's animation. Where the sequence has something only sequences can, what's played by the name has to
		/// be the sequence, so its animation gets another one.
		/// </summary>
		void AddClips()
		{
			var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			foreach ( var sequence in model.Sequences )
			{
				if ( string.IsNullOrEmpty( sequence.Name ) ) Error( "An animation has no name", sequence );
				else if ( !names.Add( sequence.Name ) ) Error( $"More than one animation is called \"{sequence.Name}\"", sequence );
				else if ( string.IsNullOrEmpty( sequence.Activity ) && sequence.ActivityModifiers.Count > 0 ) context.Warning( "Its activity modifiers do nothing, because it has no activity", sequence.Name );
			}
			if ( failed ) return;

			foreach ( var clip in model.Sequences.OfType<ModelClip>() )
			{
				var name = clip.Name;
				while ( clip.NeedsSequence && !names.Add( name ) ) name = "@" + name;
				var build = new ModelClipBuild( clip, name );
				clips.Add( build );
				byName[clip.Name] = byName[name] = build;
			}
			if ( clips.Count > 0 && model.Skeleton.Count == 0 && model.Morphs.Count == 0 ) context.Warning( "Its animations don't move anything, because it has no bones or morphs" );
		}

		/// <summary>Reads each file once, however many clips are from it, and samples them all.</summary>
		void Load()
		{
			var files = new Dictionary<string, List<(ModelClipBuild Clip, FileAnimation From, ClipFrame? Only)>>( StringComparer.OrdinalIgnoreCase );
			foreach ( var clip in clips )
			{
				switch ( Origin( clip.Clip, out var only ) )
				{
					case FileAnimation file:
						if ( !files.TryGetValue( file.File, out var users ) ) files.Add( file.File, users = [] );
						users.Add( (clip, file, only) );
						CheckRange( clip );
						break;
					case MorphAnimation morph:
						clip.Tracks = MorphPose( morph );
						break;
				}
			}
			if ( failed ) return;

			var rules = new BoneRules( model.Place, new bool[model.Skeleton.Count], new bool[model.Skeleton.Count] );
			foreach ( var markup in model.BoneMarkup )
			{
				if ( model.Skeleton.Find( markup.Bone ) is not (>= 0 and var bone) ) continue;
				rules.KeepPosition[bone] = markup.IgnorePosition;
				rules.KeepRotation[bone] = markup.IgnoreRotation;
			}

			Parallel.ForEach( Partitioner.Create( files, EnumerablePartitionerOptions.NoBuffering ), file =>
			{
				if ( context.Token.IsCancellationRequested ) return;
				var clip = file.Value[0].Clip;
				try
				{
					var scene = model.Load( file.Key );
					foreach ( var (user, from, only) in file.Value )
					{
						clip = user;
						var sampling = from.Sampling with { KeepScale = clip.Clip.EnableScale };
						if ( IsBackwards( sampling ) ) sampling = sampling with { EndFrame = sampling.StartFrame };
						clip.Tracks = AnimationTracks.Sample( scene, model.Skeleton, model.Morphs, sampling, rules, only );
					}
				}
				catch ( CompileException problem )
				{
					clip.Error( problem.Message );
				}
			} );
			context.Token.ThrowIfCancellationRequested();
			Report();
		}

		static bool IsBackwards( AnimationSampling sampling ) => sampling.EndFrame >= 0 && sampling.EndFrame < sampling.StartFrame;

		static void CheckRange( ModelClipBuild clip )
		{
			if ( clip.Clip is not FileAnimation { Sampling: var sampling } ) return;
			if ( IsBackwards( sampling ) ) clip.Warning( $"It ends on frame {sampling.EndFrame}, before it starts, so it's only frame {sampling.StartFrame}" );
			else if ( sampling.Holds?.FirstOrDefault( x => x.Count > 0 && (x.Frame < Math.Max( 0, sampling.StartFrame ) || (sampling.EndFrame >= 0 && x.Frame > sampling.EndFrame)) ) is { Count: > 0 } hold ) clip.Warning( $"Frame {hold.Frame} can't be held, because it isn't in it" );
		}

		/// <summary>What a clip's frames are from: itself, or for a frame of another clip what that one is from.</summary>
		/// <param name="only">Which of the frames it is.</param>
		ModelClip Origin( ModelClip clip, out ClipFrame? only )
		{
			only = null;
			var from = clip;
			for ( var i = 0; from is FrameAnimation frame; i++ )
			{
				var source = Find( frame.Animation )?.Clip;
				if ( source is null or CrossfadeAnimation || i > clips.Count )
				{
					Error( source is null ? $"The animation to take a frame of, \"{frame.Animation}\", isn't in the model" : $"A frame can't be taken of \"{frame.Animation}\"", clip );
					return null;
				}

				// A frame of a single frame is that frame
				only = source is FileAnimation || only is null ? frame.Frame : only;
				from = source;
			}
			return from;
		}

		AnimationTracks MorphPose( MorphAnimation morph )
		{
			var tracks = new AnimationTracks( model.Skeleton, model.Morphs, 1 );
			var found = false;
			foreach ( var (name, weight) in morph.Weights.Where( x => x.Weight != 0 ) )
			{
				for ( var i = 0; i < model.Morphs.Count; i++ )
				{
					if ( !model.Morphs[i].Equals( name, StringComparison.OrdinalIgnoreCase ) ) continue;
					tracks.Channels[i][0] = weight;
					found = true;
				}
			}

			if ( !found && morph.Weights.Any( x => x.Weight != 0 ) ) withoutMorphs.Add( morph.Name );
			return tracks;
		}

		/// <summary>Clips that can be done at the same time, after those they're made from.</summary>
		IEnumerable<List<ModelClipBuild>> InOrder()
		{
			var levels = new List<List<ModelClipBuild>>();
			foreach ( var clip in clips ) LevelOf( clip );
			return failed ? [] : levels;

			int LevelOf( ModelClipBuild clip )
			{
				if ( clip.Level != ModelClipBuild.Unknown ) return clip.Level;
				clip.Level = ModelClipBuild.BeingFound;
				var level = 0;
				foreach ( var name in clip.MadeFrom )
				{
					if ( Find( name ) is not { } other ) continue;
					other.IsUsed = true;
					var below = LevelOf( other );
					if ( below == ModelClipBuild.BeingFound )
					{
						Error( $"\"{clip.Clip.Name}\" is made from \"{other.Clip.Name}\", which is made from it", clip.Clip );
						below = 0;
					}
					level = Math.Max( level, below + 1 );
				}
				while ( levels.Count <= level ) levels.Add( [] );
				levels[level].Add( clip );
				return clip.Level = level;
			}
		}

		/// <summary>In the document's order, whichever was done first.</summary>
		void Report()
		{
			foreach ( var clip in clips )
			{
				foreach ( var (message, isError) in clip.TakeProblems() )
				{
					if ( isError ) Error( message, clip.Clip );
					else context.Warning( message, clip.Clip.Name );
				}
			}
		}

		Kv3ObjectValue WriteAnimations()
		{
			var pool = new SegmentPool();
			var data = new Kv3ObjectValue
			{
				{ "m_name", "" },
				{ "m_animArray", Kv3Format.List( clips, x => x.ToKv3( context, pool ) ) },
				{ "m_decoderArray", Kv3Format.List( SegmentPacking.Decoders, x => new Kv3ObjectValue { { "m_szName", x.Name }, { "m_nVersion", 0 }, { "m_nType", x.Type } } ) },
			};
			pool.Write( data );
			return data;
		}

		/// <summary>The engine puts the other blocks in the empty places.</summary>
		Kv3ObjectValue WriteGroup() => new()
		{
			{ "m_nFlags", 0 },
			{ "m_name", "" },
			{ "m_localHAnimArray", new Kv3ArrayValue { Kv3NullValue.Instance } },
			{ "m_includedGroupArray", new Kv3ArrayValue() },
			{ "m_directHSeqGroup", Kv3NullValue.Instance },
			{ "m_decodeKey", channels.ToKv3() },
			{
				"m_retarget", new Kv3ObjectValue
				{
					{ "m_bEnableRetarget", 0 },
					{ "m_nRetargetStyle", 0 },
					{ "m_element", new Kv3ArrayValue() },
					{ "m_chain", new Kv3ArrayValue() },
					{ "m_replicated", new Kv3ArrayValue() },
				}
			},
			{ "m_szScripts", new Kv3ArrayValue() },
		};
	}
}
