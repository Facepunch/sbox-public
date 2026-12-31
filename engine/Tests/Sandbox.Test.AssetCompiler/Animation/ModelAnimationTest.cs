using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Borealis.Source2.Resources;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Animation;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

/// <summary>The animation inside a model, from sources made here.</summary>
[TestClass]
public class ModelAnimationTest
{
	static readonly AnimationSkeleton skeleton = new( ["root", "arm", "hand"], [-1, 0, 1],
		[BoneTransform.Identity, new( new( 10, 0, 0 ), Quaternion.Identity ), new( new( 5, 0, 0 ), Quaternion.Identity )] );

	sealed class AnimationOnly( ModelAnimation model ) : TypeCompiler
	{
		public override string Identifier => "TestModel";
		public override string Extension => "vmdl";
		public override IReadOnlyList<(string, uint)> Versions => [("Test", 1)];

		public override void Compile( CompileContext context )
		{
			context.BlocksFirst = true;
			context.WriteBlock( "CTRL", new Kv3ObjectValue { { "embedded_animation", ModelAnimationCompiler.Compile( context, model )?.Write( context ) ?? (Kv3Value)Kv3NullValue.Instance } } );
		}
	}

	/// <summary>A file of so many frames that says where each bone is in the model.</summary>
	static SourceScene Scene( int frames, params Func<int, Transform>[] bones )
	{
		var scene = new SourceScene();
		var animation = new SourceAnimation { FrameCount = frames, FramesPerSecond = 30 };
		for ( var i = 0; i < bones.Length; i++ )
		{
			scene.Nodes.Add( new SourceNode { Name = skeleton.Names[i], Parent = i - 1, IsBone = true, IsJoint = true, Local = Transform.Zero } );
			animation.World.Add( i, [.. Enumerable.Range( 0, frames ).Select( bones[i] )] );
		}
		animation.Morphs.Add( "blink", [.. Enumerable.Range( 0, frames ).Select( x => x / 100f )] );
		scene.Animations.Add( animation );
		return scene;
	}

	/// <summary>A root that goes somewhere, an arm that turns and a hand that stays on it.</summary>
	static SourceScene Wave( int frames )
	{
		static Transform Arm( int x ) => new( new( 1000.1f + x * 7.3f, 0, 3 ), Rotation.From( 20 * MathF.Sin( x * 0.2f ), x * 2, 0 ) );
		return Scene( frames, x => new( new( 990.1f + x * 7.3f, 0, 3 ) ), Arm, x => Arm( x ).ToWorld( new Transform( new( 5.3f, 1, 0 ) ) ) );
	}

	static FileAnimation File( string name, params ClipStep[] steps ) => new() { Name = name, File = "wave", Steps = steps };

	static ModelAnimation Model( params ModelSequence[] sequences ) => new() { Path = "a.vmdl", Skeleton = skeleton, Morphs = ["blink"], Load = _ => Wave( 200 ), Sequences = sequences };

	static CompileSession Compile( ModelAnimation model )
	{
		using var content = new TestContent();
		return content.Compile( content.Write( "a.vmdl", "" ), null, new AnimationOnly( model ) );
	}

	static Compiled Build( ModelAnimation model, params string[] warnings )
	{
		var session = Compile( model );
		var messages = string.Join( "\n", session.Messages );
		Assert.IsFalse( session.Failed, messages );
		Assert.AreEqual( warnings.Length, session.Messages.Count, messages );
		foreach ( var warning in warnings ) StringAssert.Contains( messages, warning );
		return new Compiled( ResourceFile.Read( session.Outputs[^1].Data ) );
	}

	static void Fails( ModelAnimation model, string message )
	{
		var session = Compile( model );
		Assert.IsTrue( session.Failed, message );
		StringAssert.Contains( string.Join( "\n", session.Messages ), message );
	}

	static Dictionary<string, object> Object( object value ) => (Dictionary<string, object>)value;
	static Dictionary<string, object>[] Objects( object value ) => [.. ((object[])value).Cast<Dictionary<string, object>>()];
	static float Number( object value ) => Convert.ToSingle( value, CultureInfo.InvariantCulture );
	static float[] Numbers( object value ) => [.. ((object[])value).Select( Number )];

	/// <summary>The blocks, and what's in their segments.</summary>
	sealed class Compiled
	{
		public Dictionary<string, object> Animations { get; }
		public Dictionary<string, object>[] Sequences { get; }
		public Dictionary<string, object> Group { get; }

		readonly byte[][] segments;
		readonly int[] channels;

		public Compiled( ResourceFile file )
		{
			Dictionary<string, object> Block( string name ) => Object( Kv3.Read( file.Block( name ) ) );
			var control = Object( Block( "CTRL" )["embedded_animation"] );
			foreach ( var (key, name) in new[] { ("anim_data_block", "ANIM"), ("seqgroup_data_block", "ASEQ"), ("group_data_block", "AGRP") } ) Assert.AreEqual( name, file.Entries[(int)Number( control[key] )].Type );

			(Animations, Group) = (Block( "ANIM" ), Block( "AGRP" ));
			Sequences = Objects( Block( "ASEQ" )["m_localS1SeqDescArray"] );
			References = [.. ((object[])Block( "ASEQ" )["m_localSequenceNameArray"]).Cast<string>()];
			segments = [.. Objects( Animations["m_segmentArray"] ).Select( x => (byte[])x["m_container"] )];
			channels = [.. Objects( Animations["m_segmentArray"] ).Select( x => (int)Number( x["m_nLocalChannel"] ) )];
		}

		public string[] References { get; }

		public Dictionary<string, object> Animation( string name ) => Objects( Animations["m_animArray"] ).Single( x => (string)x["m_name"] == name );

		public int FrameCount( string name ) => (int)Number( Object( Animation( name )["m_pData"] )["m_nFrames"] );

		public short[] Formats => [.. segments.Select( x => BitConverter.ToInt16( x ) )];

		public int SegmentCount => segments.Length;

		public BoneTransform[] Pose( string name, int frame ) => Decode( name, frame ).Pose;

		public (BoneTransform[] Pose, float Blink) Decode( string name, int frame )
		{
			var data = Object( Animation( name )["m_pData"] );
			var perBlock = (int)Number( data["m_nFramesPerBlock"] );
			var count = FrameCount( name );
			var (block, local) = perBlock == 0 ? (0, frame) : frame == count - 1 && count > perBlock ? (count / perBlock + 1, 0) : Math.DivRem( frame, perBlock );
			var pose = skeleton.Pose.ToArray();
			var blink = 0f;
			foreach ( var index in Numbers( Objects( data["m_frameblockArray"] )[block]["m_segmentIndexArray"] ) )
			{
				var segment = segments[(int)index];
				var header = MemoryMarshal.Cast<byte, ushort>( segment );
				var count2 = (int)header[2];
				var values = segment.AsSpan( 8 + count2 * 2 );
				for ( var i = 0; i < count2; i++ )
				{
					var bone = header[4 + i] / 2;
					ReadOnlySpan<byte> At( ReadOnlySpan<byte> all, int size, int row, int from = 0 ) => all[(from + (row * count2 + i) * size)..];
					switch ( header[0] )
					{
						case 0: blink = MemoryMarshal.Read<float>( At( values, 4, 0 ) ); break;
						case 1: blink = MemoryMarshal.Read<float>( At( values, 4, local ) ); break;
						case 2: pose[bone] = pose[bone] with { Position = Halves( At( values, 6, 0 ) ) }; break;
						case 3: pose[bone] = pose[bone] with { Position = MemoryMarshal.Read<Vector3>( At( values, 12, 0 ) ) }; break;
						case 4: pose[bone] = pose[bone] with { Position = Halves( At( values, 6, local ) ) }; break;
						case 5: pose[bone] = pose[bone] with { Position = MemoryMarshal.Read<Vector3>( At( values, 12, 0 ) ) + Halves( At( values, 6, local, count2 * 12 ) ) }; break;
						case 6: pose[bone] = pose[bone] with { Position = MemoryMarshal.Read<Vector3>( At( values, 12, local ) ) }; break;
						case 7: pose[bone] = pose[bone] with { Rotation = Unpack( At( values, 6, 0 ) ) }; break;
						case 8: pose[bone] = pose[bone] with { Rotation = Unpack( At( values, 6, local ) ) }; break;
						case 9: pose[bone] = pose[bone] with { Rotation = MemoryMarshal.Read<Quaternion>( At( values, 16, local ) ) }; break;
						default: Assert.Fail( $"format {header[0]} of channel {channels[(int)index]}" ); break;
					}
				}
			}
			return (pose, blink);
		}

		static Vector3 Halves( ReadOnlySpan<byte> packed )
		{
			var halves = MemoryMarshal.Cast<byte, Half>( packed );
			return new( (float)halves[0], (float)halves[1], (float)halves[2] );
		}

		static Quaternion Unpack( ReadOnlySpan<byte> packed )
		{
			var parts = MemoryMarshal.Cast<byte, ushort>( packed );
			var first = (parts[0] >> 15 << 1) | (parts[1] >> 15);
			var rotation = new Quaternion();
			for ( var i = 0; i < 3; i++ ) rotation[(first + i) % 4] = ((parts[i] & 0x7fff) - 16384) / 23168f;
			var largest = MathF.Sqrt( MathF.Max( 0, 1 - rotation.LengthSquared() ) );
			rotation[(first + 3) % 4] = parts[2] >> 15 != 0 ? -largest : largest;
			return rotation;
		}
	}

	static BoneTransform World( BoneTransform[] pose, int bone ) => skeleton.Parents[bone] is >= 0 and var parent ? World( pose, parent ) * pose[bone] : pose[bone];

	static void AreClose( BoneTransform expected, BoneTransform actual, string message )
	{
		Assert.IsTrue( (expected.Position - actual.Position).Length < 0.01f, $"{message} at {actual.Position}, not {expected.Position}" );
		Assert.IsTrue( MathF.Abs( Quaternion.Dot( expected.Rotation, actual.Rotation ) ) > 0.999999f, $"{message} turned {actual.Rotation}, not {expected.Rotation}" );
	}

	[TestMethod]
	public void EveryFrameComesBack()
	{
		var source = Wave( 200 ).Animations[0];
		var exact = File( "exact" );
		exact.DisableCompression = true;
		var part = File( "part" );
		part.Sampling = new( StartFrame: 20, EndFrame: 40 );
		var model = Build( Model( File( "wave" ), exact, part ) );

		// Long ones are in blocks, and short ones aren't
		Assert.AreEqual( 30, Number( Object( model.Animation( "wave" )["m_pData"] )["m_nFramesPerBlock"] ) );
		Assert.AreEqual( 0, Number( Object( model.Animation( "part" )["m_pData"] )["m_nFramesPerBlock"] ) );
		Assert.AreEqual( 21, model.FrameCount( "part" ) );
		foreach ( var (name, first) in new[] { ("wave", 0), ("exact", 0), ("part", 20) } )
		{
			for ( var frame = 0; frame < model.FrameCount( name ); frame++ )
			{
				var (pose, blink) = model.Decode( name, frame );
				for ( var bone = 0; bone < 3; bone++ ) AreClose( BoneTransform.From( source.World[bone][first + frame], 1 ), World( pose, bone ), $"{name} {skeleton.Names[bone]} {frame}" );
				Assert.AreEqual( (first + frame) / 100f, blink, 1e-6f );
			}
		}
		foreach ( var format in new[] { 1, 2, 7, 8, 9 } ) CollectionAssert.Contains( model.Formats, (short)format );

		var bounds = Objects( Animations( model ) ).Single( x => (string)x["m_name"] == "wave" );
		Assert.AreEqual( 1000.1f + 199 * 7.3f, Numbers( ((object[])bounds["m_vecBoneWorldMax"])[1] )[0], 0.01f );

		static object Animations( Compiled model ) => model.Animations["m_animArray"];
	}

	[TestMethod]
	public void ClipsWithTheSameFramesShareThem()
	{
		var one = Build( Model( File( "a" ) ) ).SegmentCount;
		Assert.AreEqual( one, Build( Model( File( "a" ), File( "b" ) ) ).SegmentCount );
	}

	[TestMethod]
	public void DocumentsChangeWhatFilesDo()
	{
		var held = File( "held" );
		held.Sampling = new( StartFrame: 1, EndFrame: 3, Holds: [(2, 2), (3, 0)] );
		var backwards = File( "backwards" );
		backwards.Sampling = new( StartFrame: 9, EndFrame: 4 );
		var last = new FrameAnimation { Name = "last", Animation = "held", Frame = ClipFrame.Last };
		var model = Model( held, backwards, last );
		var compiled = Build( new()
		{
			Path = model.Path,
			Skeleton = skeleton,
			Morphs = model.Morphs,
			Load = model.Load,
			Sequences = model.Sequences,
			Place = x => x with { Position = x.Position * 0.5f },
			BoneMarkup = [new( "ARM", true, false ), new( "hand", false, true )],
		}, "ends on frame 4, before it starts" );

		float[] roots = [.. Enumerable.Range( 0, compiled.FrameCount( "held" ) ).Select( x => compiled.Pose( "held", x )[0].Position.x * 2 )];
		foreach ( var (x, expected) in roots.Zip( [1, 2, 2, 2, 3] ) ) Assert.AreEqual( 990.1f + expected * 7.3f, x, 0.01f );
		Assert.AreEqual( 5, roots.Length );
		Assert.AreEqual( 1, compiled.FrameCount( "backwards" ) );
		Assert.AreEqual( (990.1f + 3 * 7.3f) / 2, compiled.Pose( "last", 0 )[0].Position.x, 0.01f );

		var pose = compiled.Pose( "held", 4 );
		Assert.AreEqual( skeleton.Pose[1].Position, pose[1].Position );
		Assert.AreEqual( 1, MathF.Abs( pose[2].Rotation.W ), 1e-6f );
		Assert.IsTrue( MathF.Abs( pose[1].Rotation.W ) < 0.9999f );
	}

	[TestMethod]
	public void WhatIsSubtractedCanBeAddedBack()
	{
		var model = Build( Model( File( "wave" ), File( "@added", new SubtractStep( "wave", 7 ) ), File( "own", new SubtractStep( "OWN", 3 ) ), File( "lost", new SubtractStep( "nothing", 0 ) ) ), "Nothing is subtracted" );
		var under = model.Pose( "wave", 7 );
		for ( var frame = 0; frame < 200; frame += 13 )
		{
			var (whole, added) = (model.Pose( "wave", frame ), model.Pose( "@added", frame ));
			for ( var bone = 0; bone < 3; bone++ )
				AreClose( whole[bone], new( under[bone].Position + added[bone].Position, under[bone].Rotation * added[bone].Rotation ), $"{skeleton.Names[bone]} {frame}" );
		}
		foreach ( var bone in model.Pose( "own", 3 ) )
		{
			Assert.AreEqual( 0, bone.Position.Length, 1e-3f );
			Assert.AreEqual( 1, MathF.Abs( bone.Rotation.W ) );
		}
	}

	[TestMethod]
	public void MotionIsTakenOutOfTheRoot()
	{
		var clip = File( "walk", new ExtractMotionStep( new() { Axes = MotionAxes.X, Frames = [0] } ) );
		clip.IsLooping = true;
		var model = Build( Model( clip ) );
		var move = Objects( model.Animation( "walk" )["m_movementArray"] ).Single();
		Assert.AreEqual( 199, Number( move["endframe"] ) );
		Assert.AreEqual( 199 * 7.3f, Numbers( move["position"] )[0], 0.05f );
		Assert.AreEqual( model.Pose( "walk", 0 )[0].Position.x, model.Pose( "walk", 199 )[0].Position.x, 0.01f );
	}

	[TestMethod]
	public void SequencesSayHowClipsArePlayed()
	{
		var masked = File( "masked" );
		masked.WeightList = "upper";
		masked.Activity = "ACT_WAVE";
		masked.ActivityModifiers = [("angry", 3)];
		masked.Layers = [new( "plain", new( 0, 10, 20, 199 ) ), new( "gone" )];
		var idle = File( "idle" );
		idle.ActivityModifiers = [("angry", 3)];
		var model = Model( masked, File( "plain" ), idle, new EmptySequence { Name = "bindPose", FrameCount = 4 },
			new BlendSequence { Name = "aim", RowParameter = "PITCH", ColumnParameter = "yaw", Rows = [-1, 1], Columns = [-9, 0, 9], Names = [["plain", "idle", "plain"], ["masked", "plain", "idle"]] },
			new BlendSequence { Name = "broken", RowParameter = "roll", Rows = [0], Names = [["plain"]] } );
		var compiled = Build( new()
		{
			Path = model.Path,
			Skeleton = skeleton,
			Morphs = model.Morphs,
			Load = model.Load,
			Sequences = model.Sequences,
			PoseParameters = [new( "pitch", -1, 1 ), new( "yaw", -9, 9 )],
			WeightLists = [new( "upper", 0, [("arm", 1), ("tail", 1)] )],
		}, "\"gone\" isn't in the model", "no pose parameter called \"roll\"", "it has no activity" );

		// What plays the clip has its name, so the clip gets another
		CollectionAssert.AreEqual( new[] { "@masked", "plain", "idle" }, Objects( compiled.Animations["m_animArray"] ).Select( x => (string)x["m_name"] ).ToArray() );
		CollectionAssert.AreEqual( new[] { "masked", "plain", "idle", "bindPose", "aim" }, compiled.Sequences.Select( x => (string)x["m_sName"] ).ToArray() );

		string[] Played( Dictionary<string, object> sequence ) => [.. Numbers( Object( sequence["m_fetch"] )["m_localReferenceArray"] ).Select( x => compiled.References[(int)x] )];
		var first = compiled.Sequences[0];
		CollectionAssert.AreEqual( new[] { "@masked" }, Played( first ) );
		Assert.AreEqual( 1, Number( first["m_nLocalWeightlist"] ) );
		CollectionAssert.AreEqual( new[] { "ACT_WAVE", "angry" }, Objects( first["m_activityArray"] ).Select( x => (string)x["m_name"] ).ToArray() );
		var layer = Objects( first["m_autoLayerArray"] ).Single();
		CollectionAssert.AreEqual( new[] { 0, 10 / 199f, 20 / 199f, 1 }, new[] { "m_start", "m_peak", "m_tail", "m_end" }.Select( x => Number( layer[x] ) ).ToArray() );

		// Down each column in turn
		var aim = compiled.Sequences[4];
		CollectionAssert.AreEqual( new[] { "plain", "masked", "idle", "plain", "plain", "idle" }, Played( aim ) );
		CollectionAssert.AreEqual( new float[] { -1, 1, -1, 1, -1, 1 }, Numbers( Object( aim["m_fetch"] )["m_poseKeyArray0"] ) );
		CollectionAssert.AreEqual( new float[] { -9, -9, 0, 0, 9, 9 }, Numbers( Object( aim["m_fetch"] )["m_poseKeyArray1"] ) );
		Assert.AreEqual( 0, Played( compiled.Sequences[3] ).Length );
	}

	[TestMethod]
	public void PosesOfMorphsLeaveTheBonesAlone()
	{
		ModelSequence[] poses = [new MorphAnimation { Name = "wink", Weights = [("BLINK", 0.75f), ("smile", 1)] }, new MorphAnimation { Name = "grin", Weights = [("smile", 1)] }];
		var made = Build( Model( poses ), "that these set: grin" );
		var (pose, blink) = made.Decode( "@wink", 0 );
		Assert.AreEqual( 0.75f, blink, 1e-3f );
		CollectionAssert.AreEqual( skeleton.Pose.ToArray(), pose );
		Assert.AreEqual( 0f, made.Decode( "@grin", 0 ).Blink );

		// Every kind of character shares them, whether or not it has a face
		Build( new ModelAnimation { Path = "a.vmdl", Skeleton = skeleton, Sequences = poses } );
	}

	[TestMethod]
	public void LockedChainsSayWhereTheyGoNext()
	{
		// The end of the chain goes 1 forward each frame, except while it's locked
		var driven = new AnimationSkeleton( ["root", "arm", "driver"], [-1, 0, -1], [BoneTransform.Identity, BoneTransform.Identity, BoneTransform.Identity] );
		var scene = Scene( 11, _ => Transform.Zero, x => new( new( x, 0, 0 ) ) );
		var clip = File( "a" );
		clip.IkLocks = [new( "leg", 2, 4, 6 ), new( "wing", 0, 1, 2 )];
		var compiled = Build( new() { Skeleton = driven, Load = _ => scene, Sequences = [clip], IkChains = [new( "leg", "arm", "driver" )] }, "no IK chain called \"wing\"" );

		float[] Along( Func<Vector3, float> part ) => [.. Enumerable.Range( 0, 11 ).Select( x => part( compiled.Pose( "a", x )[2].Position ) )];
		CollectionAssert.AreEqual( new[] { 0, 0, 1, 1, 1, 0.5f, 0, 0, 0, 0, 0 }, Along( x => x.z ) );
		CollectionAssert.AreEqual( new float[] { 2, 1, 8, 7, 6, 5, 4, 3, 2, 1, 0 }, Along( x => x.x ) );
	}

	[TestMethod]
	public void StepsOfFeetAreFound()
	{
		// On the ground, then up and forward from frame 10 to 20, then on the ground again
		static Transform Foot( int x )
		{
			var t = Math.Clamp( (x - 10) / 10f, 0, 1 );
			return new( new( t * 30, 0, 4 + 10 * MathF.Sin( t * MathF.PI ) ) );
		}
		var compiled = Build( new()
		{
			Skeleton = skeleton,
			Load = _ => Scene( 31, _ => Transform.Zero, Foot ),
			Sequences = [File( "step" ), File( "added", new SubtractStep( "step", 0 ) )],
			Feet = [new( "left", "arm", new( 6, 0, -4 ), new( -2, 0, -4 ) )],
		} );

		var foot = Objects( compiled.Sequences[0]["m_footMotion"] ).Single();
		Assert.AreEqual( "left", foot["m_name"] );

		// From where it stands at first to where it stands after, and from there around the end of the clip
		var steps = Objects( foot["m_strides"] );
		Assert.AreEqual( 2, steps.Length );
		var step = Object( steps[0]["m_definition"] );
		var start = Number( Object( step["m_stanceCycle"] )["m_flCycle"] ) * 30;
		var path = Objects( Object( steps[0]["m_trajectories"] )["m_trajectories"] );
		float Frame( string name ) => start + Number( Object( step[name] )["m_flCycle"] ) * (path.Length - 1);
		Assert.IsTrue( start is >= 0 and <= 10, $"stands at {start}" );
		Assert.IsTrue( Frame( "m_footLiftCycle" ) is >= 8 and <= 12, $"lifts at {Frame( "m_footLiftCycle" )}" );
		Assert.IsTrue( Frame( "m_footLandCycle" ) is >= 18 and <= 22, $"lands at {Frame( "m_footLandCycle" )}" );
		CollectionAssert.AreEqual( new float[] { 6, 0, 0 }, Numbers( step["m_vStancePositionMS"] ).Select( x => MathF.Round( x, 2 ) ).ToArray() );
		Assert.AreEqual( 10, path.Max( x => Numbers( x["m_vOffset"] )[2] ), 0.2f );
		Assert.IsTrue( (bool)Objects( compiled.Sequences[1]["m_footMotion"] ).Single()["m_bAdditive"] );
	}

	[TestMethod]
	public void FadesOfFadesCanOnlyGetSoLong()
	{
		var clips = new List<ModelSequence> { File( "0" ) };
		for ( var i = 1; i <= 12; i++ ) clips.Add( new CrossfadeAnimation { Name = $"{i}", From = $"{i - 1}", To = $"{i - 1}", FramesFromEnd = 1, FramesFromStart = 1, Full = true } );
		var session = Compile( new() { Skeleton = new( ["root"], [-1], [BoneTransform.Identity] ), Load = _ => Wave( 200 ), Sequences = clips } );

		// Each is almost twice as long as the one before, and only the first that's too long is wrong
		Assert.IsTrue( session.Failed );
		StringAssert.Contains( session.Messages.Single().Text, "can't have more than 216000" );
	}

	[TestMethod]
	public void SizesArePackedABlockAtATime()
	{
		const int frames = 50000;
		var tracks = new AnimationTracks( skeleton, [], frames );
		for ( var i = 0; i < frames; i++ ) tracks.Bones[1][i] = tracks.Bones[1][i] with { Scale = i };
		var channels = new ModelChannels( skeleton, [] );
		channels.Pack( tracks, 0, 31, false, true );

		var before = GC.GetAllocatedBytesForCurrentThread();
		var sizes = channels.Pack( tracks, 600, 31, false, true ).Single( x => x.Channel == 2 && x.Frames > 1 );
		Assert.IsTrue( GC.GetAllocatedBytesForCurrentThread() - before < frames, "It doesn't go over the rest of the clip" );
		CollectionAssert.AreEqual( Enumerable.Range( 600, 31 ).Select( x => (float)x ).ToArray(), MemoryMarshal.Cast<byte, float>( sizes.Data.AsSpan( 10 ) ).ToArray() );
	}

	[TestMethod]
	public void ModelsWithoutAnimationHaveNone()
	{
		using var content = new TestContent();
		var file = content.Build( content.Write( "a.vmdl", "" ), new AnimationOnly( Model() ) );
		CollectionAssert.AreEqual( new[] { "CTRL" }, file.Entries.Select( x => x.Type ).Where( x => x.All( char.IsAsciiLetterUpper ) && x is "CTRL" or "ANIM" or "ASEQ" or "AGRP" ).ToArray() );
	}

	[TestMethod]
	public void BonesArentNeeded()
	{
		static ModelAnimation Boneless( string[] morphs, params ModelSequence[] sequences ) => new() { Path = "a.vmdl", Morphs = morphs, Load = _ => Wave( 200 ), Sequences = sequences };

		var still = Build( Boneless( [], new EmptySequence { Name = "bindPose" } ) );
		Assert.AreEqual( "bindPose", still.Sequences.Single()["m_sName"] );
		Assert.AreEqual( 0, Objects( still.Animations["m_animArray"] ).Length );

		// Faces can move without any
		var steps = new ClipStep[] { new AlignStep( "a", "", MotionAxes.X, default, default ), new ExtractMotionStep( new() { Axes = MotionAxes.X, Frames = [0] } ), new SubtractStep( "a", 0 ) };
		var face = Build( Boneless( ["blink"], File( "a" ), File( "b", steps ) ), "It isn't aligned", "no bones to extract motion from" );
		Assert.AreEqual( 2, Objects( face.Animations["m_animArray"] ).Length );

		Build( Boneless( [], File( "a" ) ), "no bones or morphs" );
	}

	[TestMethod]
	public void SaysWhatIsWrong()
	{
		Fails( Model( File( "" ) ), "no name" );
		Fails( Model( File( "a" ), File( "A" ) ), "More than one animation" );
		Fails( Model( File( "a", new SubtractStep( "b", 0 ) ), File( "b", new SubtractStep( "a", 0 ) ) ), "which is made from it" );
		Fails( Model( new FrameAnimation { Name = "a", Animation = "b" } ), "isn't in the model" );
		Fails( Model( new FrameAnimation { Name = "a", Animation = "b" }, new FrameAnimation { Name = "b", Animation = "a" } ), "can't be taken" );
		Fails( Model( File( "wave" ), new FrameAnimation { Name = "a", Animation = "wave", Frame = new( 200 ) } ), "no frame 200" );
		Fails( Model( new CrossfadeAnimation { Name = "a", From = "wave", To = "gone" }, File( "wave" ) ), "to fade to" );
		Fails( new() { Skeleton = skeleton, Load = _ => Scene( 2, _ => new( new( float.NaN, 0, 0 ) ) ), Sequences = [File( "a" )] }, "isn't a number" );
		Fails( new() { Skeleton = skeleton, Load = x => throw new CompileException( $"{x} is damaged" ), Sequences = [File( "a" )] }, "wave is damaged" );
	}
}
