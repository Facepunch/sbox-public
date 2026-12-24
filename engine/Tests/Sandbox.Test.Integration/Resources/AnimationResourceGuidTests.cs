using Sandbox.Animation;
using Sandbox.Engine;
using Sandbox.Resources;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace ResourceTests;

/// <summary>Animation references found by GUID after moves, which only the editor follows.</summary>
[TestClass]
public class AnimationResourceGuidTests
{
	string _assetsPath;
	string _folder;
	readonly List<Resource> _resources = [];

	[TestInitialize]
	public void Initialize()
	{
		Project.Clear();
		var project = Project.AddFromFile( "unittest/addons/resources/.sbproj" );
		_assetsPath = project.GetAssetsPath();
		_folder = $"ag2_guid_{Guid.NewGuid():N}";
		Directory.CreateDirectory( Path.Combine( _assetsPath, _folder ) );
		NativeEngine.FullFileSystem.AddProjectPath( "unittest", Project.NativeSearchPath( _assetsPath ) );
	}

	[TestCleanup]
	public void Cleanup()
	{
		if ( _folder is null ) return;
		foreach ( var resource in _resources.Distinct().Reverse() )
		{
			Game.Resources.Unregister( resource );
			resource.Destroy();
		}
		Project.Clear();
		Directory.Delete( Path.Combine( _assetsPath, _folder ), recursive: true );
	}

	T Keep<T>( T resource ) where T : Resource
	{
		Assert.IsNotNull( resource );
		Assert.IsTrue( resource.IsValid );
		_resources.Add( resource );
		return resource;
	}

	string AssetPath( string name ) => $"{_folder}/{name}";

	internal static byte[] CompileData( JsonObject data )
	{
		var kv = NativeEngine.EngineGlue.JsonToKeyValues3( data.ToJsonString() );
		try
		{
			return kv.Save();
		}
		finally
		{
			kv.DeleteThis();
		}
	}

	void WriteResource( string path, Guid guid, byte[] data )
	{
		var file = Path.Combine( _assetsPath, path );
		var writer = new ResourceWriter { ResourceVersion = path.EndsWith( ".ag", StringComparison.Ordinal ) ? (ushort)1 : (ushort)0 };
		if ( guid != Guid.Empty )
		{
			File.WriteAllText( file, "{}" );
			File.WriteAllText( file + ".meta", $$"""{"guid":"{{guid}}"}""" );
			writer.RegisterAdditionalBlock( 0x44495547, guid.ToByteArray() );
		}
		writer.SetDataBlock( data );
		File.WriteAllBytes( file + "_c", writer.ToArray() );
		if ( guid != Guid.Empty )
			NativeEngine.g_pResourceSystem.NotifyMetaFileChanged( path, true );
		Game.Resources.RegisterPath( path );
	}

	internal static JsonObject SkeletonData() => JsonNode.Parse( """
		{
			"m_boneIDs":["root"],
			"m_parentIndices":[-1],
			"m_parentSpaceReferencePose":[[0,0,0,1,0,0,0,1]]
		}
		""" ).AsObject();

	internal static JsonObject ClipData( JsonNode skeleton ) => new()
	{
		["m_skeleton"] = skeleton,
		["m_nNumFrames"] = 2,
		["m_flDuration"] = 1,
		["m_compressedPoseData"] = new JsonArray( 0 ),
		["m_compressedPoseOffsets"] = new JsonArray( 0, 0 ),
		["m_rootMotion"] = JsonNode.Parse( """{"m_nNumFrames":2,"m_transforms":[[0,0,0,1,0,0,0,1]]}""" ),
		["m_trackCompressionSettings"] = JsonNode.Parse( """
			[{
				"m_bIsRotationStatic":true,
				"m_bIsTranslationStatic":true,
				"m_bIsScaleStatic":true,
				"m_translationRangeX":{"m_flRangeStart":7},
				"m_scaleRange":{"m_flRangeStart":1}
			}]
			""" )
	};

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void ColdGuidLoadsResolveMovedSkeletonClipAndNestedGraph()
	{
		ResourceHostMode.RequireToolsMode();
		var skeletonGuid = Guid.NewGuid();
		var clipGuid = Guid.NewGuid();
		var graphGuid = Guid.NewGuid();
		var skeletonPath = AssetPath( "moved.skel" );
		var clipPath = AssetPath( "moved.anim" );
		var graphPath = AssetPath( "moved.ag" );
		// Only the new files exist: no resident resource or old-path fallback can hide a broken GUID lookup.
		WriteResource( skeletonPath, skeletonGuid, CompileData( SkeletonData() ) );
		WriteResource( clipPath, clipGuid, CompileData( ClipData( Json.ToNode( new ResourceId { Guid = skeletonGuid, Path = AssetPath( "old.skel" ) } ) ) ) );

		var builder = Graph.Builder;
		builder.SkeletonReference = new ResourceId { Guid = skeletonGuid };
		var clip = builder.Clip( new ResourceId { Guid = clipGuid, Path = AssetPath( "old.anim" ) } );
		WriteResource( graphPath, graphGuid, builder.Compile( clip, null, "Default" ) );

		var skeleton = Keep( Skeleton.Load( new ResourceId { Guid = skeletonGuid } ) );
		Assert.AreEqual( skeletonPath, skeleton.Name );
		Assert.AreEqual( 1, skeleton.BoneCount );
		var animation = Keep( Clip.Load( new ResourceId { Guid = clipGuid, Path = "wrong-extension.vmdl" } ) );
		Assert.AreEqual( clipPath, animation.Name );
		Assert.IsTrue( animation.IsBound );
		Assert.AreSame( skeleton, Keep( animation.Skeleton ) );
		Assert.AreEqual( 7f, animation.GetLocalTransform( 0, 0 ).Position.x );

		var graph = Keep( Graph.Load( new ResourceId { Guid = graphGuid } ) );
		Assert.AreEqual( graphPath, graph.Name );
		Assert.AreEqual( clipPath, graph.GetAnimationSlotName( 0 ) );

		var parent = Graph.Builder;
		parent.SkeletonReference = new ResourceId { Guid = skeletonGuid };
		using var nested = parent.Create( parent.ReferencedGraph( new ResourceId { Guid = graphGuid, Path = AssetPath( "old.ag" ) } ) );
		Assert.IsNotNull( nested );
		Assert.IsTrue( nested.IsValid );

		Game.Resources.Unregister( graph );
		graph.Destroy();
		var fresh = Keep( Graph.Load( new ResourceId { Guid = graphGuid } ) );
		Assert.AreNotSame( graph, fresh );
		Assert.AreEqual( graphPath, fresh.Name );
		Assert.AreEqual( clipPath, fresh.GetAnimationSlotName( 0 ) );
	}

	[TestMethod]
	public void LegacyCompiledReferencesStillBindAndSample()
	{
		var skeletonPath = AssetPath( "legacy.skel" );
		WriteResource( skeletonPath, Guid.NewGuid(), CompileData( SkeletonData() ) );
		var clipPath = AssetPath( "legacy.anim" );
		WriteResource( clipPath, Guid.NewGuid(), CompileData( ClipData( JsonValue.Create( skeletonPath ) ) ) );
		var clip = Keep( Clip.Load( clipPath ) );
		Assert.IsTrue( clip.IsBound );
		Assert.AreEqual( skeletonPath, Keep( clip.Skeleton ).Name );
		Assert.AreEqual( 7f, clip.GetLocalTransform( .5f, 0 ).Position.x );
	}

	[DataTestMethod]
	[DataRow( true, false, 0f, false )]
	[DataRow( true, false, 0.5f, false )]
	[DataRow( true, false, 1f, false )]
	[DataRow( true, false, 1f, true )]
	[DataRow( true, true, 1f, false )]
	[DataRow( false, false, 1f, false )]
	[DataRow( false, true, 1f, false )]
	public void LayeredClipPlaybackDoesNotAdvanceSharedInputsTwice( bool shared, bool synchronized, float weight, bool blendedBase )
	{
		var skeletonPath = AssetPath( "layer.skel" );
		WriteResource( skeletonPath, Guid.NewGuid(), CompileData( SkeletonData() ) );
		var clipPath = AssetPath( "layer.anim" );
		WriteResource( clipPath, Guid.NewGuid(), CompileData( ClipData( JsonValue.Create( skeletonPath ) ) ) );
		var clip = Keep( Clip.Load( clipPath ) );
		Keep( clip.Skeleton );
		var builder = Graph.Builder;
		builder.Skeleton = skeletonPath;
		var baseClip = builder.Clip( clip );
		var layerClip = shared ? baseClip : builder.Clip( clip, new() { Speed = 2f } );
		var basePose = blendedBase ? builder.Blend( baseClip, builder.Clip( clip ), 0.5f ) : baseClip;
		var settings = new GraphBuilder.LayerSettings
		{
			Weight = builder.Constant( weight ),
			Synchronized = synchronized
		};
		using var graph = builder.Create( builder.Layers( basePose ).AddLayer( layerClip, settings ).AddLayer( layerClip, settings ) );
		var reference = Graph.Builder;
		reference.Skeleton = skeletonPath;
		var referenceClip = reference.Clip( clip );
		var referencePose = blendedBase ? reference.Blend( referenceClip, reference.Clip( clip ), 0.5f ) : referenceClip;
		using var referenceGraph = reference.Create( referencePose );
		var model = Keep( Model.Builder.AddBone( "root", Vector3.Zero, Rotation.Identity ).Create() );
		var world = new SceneWorld();
		try
		{
			var actor = new SceneModel( world, model, Transform.Zero ) { UseAnimGraph = true };
			actor.Animation.Graph = graph;
			var referenceActor = new SceneModel( world, model, Transform.Zero ) { UseAnimGraph = true };
			referenceActor.Animation.Graph = referenceGraph;
			for ( var i = 0; i < 24; ++i )
			{
				actor.Update( 0.125f );
				referenceActor.Update( 0.125f );
				Assert.IsTrue( actor.Animation.Debug.TryGetNode( baseClip.Index, out var actual ) );
				Assert.IsTrue( referenceActor.Animation.Debug.TryGetNode( referenceClip.Index, out var expected ) );
				Assert.IsTrue( actual.IsValid && expected.IsValid );
				Assert.AreEqual( expected.NormalizedTime, actual.NormalizedTime, 0.0001f, $"Base time at update {i}" );
				Assert.AreEqual( expected.PreviousNormalizedTime, actual.PreviousNormalizedTime, 0.0001f, $"Previous base time at update {i}" );
				Assert.IsTrue( actor.Animation.Debug.TryGetNode( layerClip.Index, out var layer ) );
				if ( shared || synchronized )
				{
					Assert.AreEqual( expected.NormalizedTime, layer.NormalizedTime, 0.0001f );
				}
				else if ( i == 0 )
				{
					Assert.AreEqual( 0.25f, layer.NormalizedTime, 0.0001f, "An independent unsynchronized layer keeps its own speed" );
				}
			}
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	[DataRow( "old.ag" )]
	[DataRow( "renamed.ag_c" )]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void NamedVariationResolvesTheMovedOwnerInsteadOfLoadingItsDefaultGraph( string hint )
	{
		ResourceHostMode.RequireToolsMode();
		var skeletonPath = AssetPath( "variation.skel" );
		WriteResource( skeletonPath, Guid.NewGuid(), CompileData( SkeletonData() ) );
		var clipPath = AssetPath( "variation.anim" );
		WriteResource( clipPath, Guid.NewGuid(), CompileData( ClipData( JsonValue.Create( skeletonPath ) ) ) );
		var ownerPath = AssetPath( "renamed.ag" );
		var ownerGuid = Guid.NewGuid();
		if ( hint == "old.ag" )
		{
			// A rename can notify the new sidecar before removal of the old one.
			var old = AssetPath( hint );
			var meta = Path.Combine( _assetsPath, old + ".meta" );
			File.WriteAllText( meta, $$"""{"guid":"{{ownerGuid}}"}""" );
			NativeEngine.g_pResourceSystem.NotifyMetaFileChanged( old, true );
			File.Delete( meta );
		}
		var child = Graph.Builder;
		child.Skeleton = skeletonPath;
		WriteResource( ownerPath, ownerGuid, child.Compile( child.ReferencePose(), null, "Default" ) );
		var variation = Graph.Builder;
		variation.Skeleton = skeletonPath;
		// Resource names are lowercase, so the compiled variation is too (case-sensitive filesystems only find it so)
		WriteResource( ownerPath + "+fast.ag", Guid.Empty, variation.Compile(
			variation.Clip( clipPath, new GraphBuilder.ClipSettings { GraphEvents = ["guid_named_variation"] } ), null, "Fast" ) );
		var parent = Graph.Builder;
		parent.Skeleton = skeletonPath;
		var root = parent.ReferencedGraph( new ResourceId { Guid = ownerGuid, Path = AssetPath( hint ) }, variation: "Fast" );
		var parentPath = AssetPath( "parent.ag" );
		WriteResource( parentPath, Guid.NewGuid(), parent.Compile( root, null, "Default" ) );
		var graph = Keep( Graph.Load( parentPath ) );
		var model = Keep( Model.Builder.AddBone( "root", Vector3.Zero, Rotation.Identity ).Create() );
		var world = new SceneWorld();
		try
		{
			var actor = new SceneModel( world, model, Transform.Zero ) { UseAnimGraph = true };
			actor.Animation.Graph = graph;
			actor.OnSoundEvent = _ => { };
			actor.Update( .016f );
			Assert.IsTrue( actor.Animation.IsValid );
			Assert.IsTrue( actor.Animation.Debug.TryGetNode( root.Index, out var info ) );
			Assert.IsTrue( info.IsValid );
			Assert.AreEqual( 1f, info.Duration );
			Assert.IsTrue( actor.Animation.IsTagActive( "guid_named_variation" ) );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void GraphOverTaskLimitFallsBackToReferencePoseAndRecovers()
	{
		ResourceHostMode.RequireToolsMode();
		var skeletonPath = AssetPath( "tasklimit.skel" );
		WriteResource( skeletonPath, Guid.NewGuid(), CompileData( SkeletonData() ) );
		var clipPath = AssetPath( "tasklimit.anim" );
		WriteResource( clipPath, Guid.NewGuid(), CompileData( ClipData( JsonValue.Create( skeletonPath ) ) ) );
		var builder = Graph.Builder;
		builder.Skeleton = skeletonPath;
		var depth = builder.FloatParameter( "depth" );
		var depth14 = builder.Clip( clipPath );
		for ( var i = 0; i < 14; i++ )
			depth14 = builder.Blend( depth14, depth14, .5f );
		var depth15 = builder.Blend( depth14, depth14, .5f );
		var root = builder.BlendSpace( depth, looping: false )
			.Add( 0f, builder.Clip( clipPath ) )
			.Add( 1f, depth14 )
			.Add( 2f, depth15 );
		using var graph = builder.Create( root );
		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		mesh.CreateVertexBuffer( 3, new Vertex[3].AsSpan() );
		mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 } );
		mesh.Bounds = new BBox( new Vector3( -16 ), new Vector3( 16 ) );
		var model = Keep( Model.Builder.AddBone( "root", Vector3.Zero, Rotation.Identity ).AddMesh( mesh ).Create() );
		var world = new SceneWorld();
		try
		{
			var actor = new SceneModel( world, model, Transform.Zero ) { UseAnimGraph = true };
			actor.Animation.Graph = graph;

			float Evaluate( float value )
			{
				Assert.IsTrue( actor.Animation.Parameters.TrySet( "depth", value ) );
				actor.Update( .016f );
				return actor.GetParentSpaceBone( 0 ).Position.x;
			}

			Assert.AreEqual( 7f, Evaluate( 0f ), .001f );
			Assert.AreEqual( 7f, Evaluate( 1f ), .001f, "Exactly MaxTasks still evaluates" );
			Assert.AreEqual( 0f, Evaluate( 2f ), .001f, "Over MaxTasks falls back to the reference pose" );
			Assert.AreEqual( 7f, Evaluate( 0f ), .001f, "Recovers once under the limit" );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void TriggerPulsesBoolForOneEvaluationAndPreservesItsValue()
	{
		ResourceHostMode.RequireToolsMode();
		var skeletonPath = AssetPath( "trigger.skel" );
		WriteResource( skeletonPath, Guid.NewGuid(), CompileData( SkeletonData() ) );
		var clipPath = AssetPath( "trigger.anim" );
		WriteResource( clipPath, Guid.NewGuid(), CompileData( ClipData( JsonValue.Create( skeletonPath ) ) ) );
		var builder = Graph.Builder;
		builder.Skeleton = skeletonPath;
		var jump = builder.BoolParameter( "b_jump" );
		var weight = builder.Switch( jump, builder.FloatParameter( "weight" ), builder.Constant( 0f ) );
		using var graph = builder.Create( builder.Blend( builder.ReferencePose(), builder.Clip( clipPath ), weight ) );
		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		mesh.CreateVertexBuffer( 3, new Vertex[3].AsSpan() );
		mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 } );
		mesh.Bounds = new BBox( new Vector3( -16 ), new Vector3( 16 ) );
		var model = Keep( Model.Builder.AddBone( "root", Vector3.Zero, Rotation.Identity ).AddMesh( mesh ).Create() );
		var world = new SceneWorld();
		try
		{
			var actor = new SceneModel( world, model, Transform.Zero ) { UseAnimGraph = true };
			var parameters = actor.Animation.Parameters;
			Assert.IsFalse( parameters.TryTrigger( "b_jump" ) );
			actor.Animation.Graph = graph;

			float Evaluate()
			{
				actor.Update( .016f );
				return actor.GetParentSpaceBone( 0 ).Position.x;
			}

			Assert.IsFalse( parameters.TryTrigger( "missing" ) );
			Assert.IsFalse( parameters.TryTrigger( "weight" ) );
			parameters.Set( "weight", 1f );
			Assert.AreEqual( 0f, Evaluate(), .001f );

			parameters.Trigger( "b_jump" );
			Assert.IsTrue( parameters.TryTrigger( "b_jump" ) );
			Assert.IsFalse( parameters.GetBool( "b_jump" ) );
			Assert.AreEqual( 7f, Evaluate(), .001f );
			Assert.IsFalse( parameters.GetBool( "b_jump" ) );
			Assert.AreEqual( 0f, Evaluate(), .001f );

			parameters.Trigger( "b_jump" );
			parameters.Set( "b_jump", true );
			Assert.AreEqual( 7f, Evaluate(), .001f );
			Assert.IsTrue( parameters.GetBool( "b_jump" ) );
			Assert.AreEqual( 7f, Evaluate(), .001f );

			parameters.Trigger( "b_jump" );
			parameters.Set( "b_jump", false );
			Assert.AreEqual( 7f, Evaluate(), .001f );
			Assert.IsFalse( parameters.GetBool( "b_jump" ) );

			parameters.Trigger( "b_jump" );
			actor.Animation.Graph = null;
			Assert.IsFalse( parameters.TryTrigger( "b_jump" ) );
			actor.Animation.Graph = graph;
			parameters.Set( "weight", 1f );
			Assert.AreEqual( 0f, Evaluate(), .001f );

			parameters.Trigger( "b_jump" );
			parameters.Reset();
			parameters.Set( "weight", 1f );
			Assert.AreEqual( 0f, Evaluate(), .001f, "Reset cancels pending triggers." );

			parameters.Trigger( "b_jump" );
			parameters.Clear( "weight" );
			parameters.Set( "weight", 1f );
			Assert.AreEqual( 7f, Evaluate(), .001f, "Clearing another parameter preserves the trigger." );

			parameters.Trigger( "b_jump" );
			parameters.Clear( "b_jump" );
			Assert.AreEqual( 0f, Evaluate(), .001f, "Clearing the trigger parameter cancels its pulse." );

			var recording = actor.Animation.Recording;
			Assert.IsTrue( recording.Start() );
			Assert.AreEqual( 0f, Evaluate(), .001f );
			recording.Stop();

			parameters.Trigger( "b_jump" );
			Assert.IsTrue( recording.StartPlayback() );
			parameters.Trigger( "b_jump" );
			recording.StopPlayback();
			parameters.Set( "weight", 1f );
			Assert.AreEqual( 0f, Evaluate(), .001f, "Stopping playback discards pending live triggers." );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void PackageClipsWithSharedGuidKeepSeparateSlots()
	{
		ResourceHostMode.RequireToolsMode();
		var skeleton = AssetPath( "package.skel" );
		WriteResource( skeleton, Guid.NewGuid(), CompileData( SkeletonData() ) );
		var guid = Guid.NewGuid();
		var first = AssetPath( "first.anim" );
		var second = AssetPath( "second.anim" );
		var target = Path.Combine( _assetsPath, _folder, "clip.bin" );
		var writer = new ResourceWriter();
		writer.RegisterAdditionalBlock( 0x44495547, guid.ToByteArray() );
		writer.SetDataBlock( CompileData( ClipData( JsonValue.Create( skeleton ) ) ) );
		File.WriteAllBytes( target, writer.ToArray() );

		NativeEngine.FullFileSystem.AddSymLink( first + "_c", "GAME", target );
		NativeEngine.FullFileSystem.AddSymLink( second + "_c", "GAME", target );
		Clip clip;
		try
		{
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			clip = Keep( Clip.Load( first ) );
			Assert.AreEqual( guid, clip.Guid );
			var builder = Graph.Builder;
			builder.Skeleton = skeleton;
			var root = builder.Clip( new ResourceId { Guid = guid, Path = first } );
			builder.Clip( new ResourceId { Guid = guid, Path = second } );
			builder.Clip( new ResourceId { Guid = guid, Path = first + "_c" } );
			using var graph = builder.Create( root );
			Assert.AreEqual( 2, graph.AnimationSlotCount );
			Assert.AreEqual( first, graph.GetAnimationSlotName( 0 ) );
			Assert.AreEqual( second, graph.GetAnimationSlotName( 1 ) );
		}
		finally
		{
			NativeEngine.FullFileSystem.RemoveSymLink( first + "_c", "GAME" );
			NativeEngine.FullFileSystem.RemoveSymLink( second + "_c", "GAME" );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		}

		Assert.AreSame( clip, Clip.Load( first ) );
		Assert.IsNull( Game.Resources.Get<Clip>( guid ) );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void SlotIdentityDoesNotMergeReusedPathsOrMixedLegacyReferences()
	{
		ResourceHostMode.RequireToolsMode();
		var skeletonPath = AssetPath( "slots.skel" );
		WriteResource( skeletonPath, Guid.NewGuid(), CompileData( SkeletonData() ) );
		var firstPath = AssetPath( "first.anim" );
		var secondPath = AssetPath( "second.anim" );
		var firstGuid = Guid.NewGuid();
		var secondGuid = Guid.NewGuid();
		WriteResource( firstPath, firstGuid, CompileData( ClipData( JsonValue.Create( skeletonPath ) ) ) );
		WriteResource( secondPath, secondGuid, CompileData( ClipData( JsonValue.Create( skeletonPath ) ) ) );

		var builder = Graph.Builder;
		builder.Skeleton = skeletonPath;
		var first = builder.Clip( new ResourceId { Guid = firstGuid, Path = secondPath } );
		builder.Clip( new ResourceId { Guid = firstGuid, Path = "another-stale.anim" } );
		builder.Clip( new ResourceId { Guid = secondGuid, Path = secondPath } );
		builder.Clip( secondPath );
		builder.Clip( new ResourceId { Guid = Guid.Empty, Path = secondPath } );
		builder.Clip( new ResourceId { Guid = Guid.Empty, Path = firstPath } );
		using var graph = builder.Create( first );
		Assert.IsNotNull( graph );
		Assert.AreEqual( 4, graph.AnimationSlotCount );
		CollectionAssert.AreEqual( new[] { firstPath, secondPath, secondPath, firstPath },
			Enumerable.Range( 0, graph.AnimationSlotCount ).Select( graph.GetAnimationSlotName ).ToArray() );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void NativeCacheHitsAreRegisteredInTheCurrentResourceLibrary()
	{
		ResourceHostMode.RequireToolsMode();
		var path = AssetPath( "context.skel" );
		var guid = Guid.NewGuid();
		WriteResource( path, guid, CompileData( SkeletonData() ) );
		var skeleton = Keep( Skeleton.Load( path ) );
		var previous = GlobalContext.Current;
		var context = new GlobalContext { TypeLibrary = previous.TypeLibrary, FileMount = previous.FileMount };
		using ( new GlobalContext.GlobalContextScope( context ) )
		{
			Assert.AreSame( skeleton, Skeleton.Load( path ) );
			Assert.IsTrue( Game.Resources.TryGet<Skeleton>( guid, out var indexed ) );
			Assert.AreSame( skeleton, indexed );
			Game.Resources.Unregister( skeleton );
		}
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void UnavailableGuidOnlyChildDoesNotDiscardItsFallbackGraph()
	{
		ResourceHostMode.RequireToolsMode();
		var skeletonPath = AssetPath( "fallback.skel" );
		WriteResource( skeletonPath, Guid.NewGuid(), CompileData( SkeletonData() ) );
		var builder = Graph.Builder;
		builder.Skeleton = skeletonPath;
		var root = builder.ReferencedGraph( new ResourceId { Guid = Guid.NewGuid() }, builder.ReferencePose() );
		using var graph = builder.Create( root );
		Assert.IsNotNull( graph );
		Assert.IsTrue( graph.IsValid );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void ClipReloadRebindsItsGuidDependencyAndInvalidatesTheCachedSkeleton()
	{
		ResourceHostMode.RequireToolsMode();
		var firstPath = AssetPath( "before.skel" );
		var secondPath = AssetPath( "after.skel" );
		var firstGuid = Guid.NewGuid();
		var secondGuid = Guid.NewGuid();
		WriteResource( firstPath, firstGuid, CompileData( SkeletonData() ) );
		WriteResource( secondPath, secondGuid, CompileData( SkeletonData() ) );
		var clipPath = AssetPath( "reload.anim" );
		var clipGuid = Guid.NewGuid();
		WriteResource( clipPath, clipGuid, CompileData( ClipData( Json.ToNode( new ResourceId { Guid = firstGuid } ) ) ) );
		var clip = Keep( Clip.Load( clipPath ) );
		var first = Keep( clip.Skeleton );
		Assert.AreEqual( firstGuid, ResourceId.Get( first ).Guid );
		WriteResource( clipPath, clipGuid, CompileData( ClipData( Json.ToNode( new ResourceId { Guid = secondGuid, Path = "stale.skel" } ) ) ) );
		NativeEngine.g_pResourceSystem.ReloadResource( clipPath );
		Assert.AreSame( clip, Clip.Load( new ResourceId { Guid = clipGuid } ) );
		var second = Keep( clip.Skeleton );
		Assert.AreNotSame( first, second );
		Assert.AreEqual( secondGuid, ResourceId.Get( second ).Guid );
		Assert.IsTrue( clip.IsBound );
		Assert.AreEqual( 7f, clip.GetLocalTransform( .5f, 0 ).Position.x );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void WrongTypeGuidDependenciesFailWithoutBindingAnIncompatibleHandle()
	{
		ResourceHostMode.RequireToolsMode();
		var skeletonPath = AssetPath( "type.skel" );
		var skeletonGuid = Guid.NewGuid();
		WriteResource( skeletonPath, skeletonGuid, CompileData( SkeletonData() ) );
		var clipPath = AssetPath( "type.anim" );
		var clipGuid = Guid.NewGuid();
		WriteResource( clipPath, clipGuid, CompileData( ClipData( JsonValue.Create( skeletonPath ) ) ) );
		Keep( Skeleton.Load( skeletonPath ) );
		Keep( Clip.Load( clipPath ) );
		var invalid = AssetPath( "invalid.anim" );
		WriteResource( invalid, Guid.NewGuid(), CompileData( ClipData( Json.ToNode( new ResourceId { Guid = clipGuid, Path = skeletonPath } ) ) ) );
		Assert.IsNull( Clip.Load( invalid ) );

		var data = SkeletonData();
		data["m_secondarySkeletons"] = new JsonArray( new JsonObject
		{
			["m_attachToBoneID"] = "root",
			["m_skeleton"] = Json.ToNode( new ResourceId { Guid = clipGuid, Path = skeletonPath } )
		} );
		var invalidSkeleton = AssetPath( "invalid.skel" );
		WriteResource( invalidSkeleton, Guid.NewGuid(), CompileData( data ) );
		Assert.IsNull( Skeleton.Load( invalidSkeleton ) );

		var invalidSecondary = ClipData( JsonValue.Create( skeletonPath ) );
		invalidSecondary["m_secondaryAnimations"] = new JsonArray( Json.ToNode( new ResourceId { Guid = skeletonGuid, Path = clipPath } ) );
		var invalidSecondaryPath = AssetPath( "invalid_secondary.anim" );
		WriteResource( invalidSecondaryPath, Guid.NewGuid(), CompileData( invalidSecondary ) );
		Assert.IsNull( Clip.Load( invalidSecondaryPath ) );

		var builder = Graph.Builder;
		builder.Skeleton = skeletonPath;
		var wrongClip = builder.Clip( new ResourceId { Guid = skeletonGuid, Path = clipPath } );
		using var invalidGraph = Graph.Create( "wrong clip type", builder.Compile( wrongClip, null, "Default" ) );
		Assert.IsNull( invalidGraph );
	}
}
