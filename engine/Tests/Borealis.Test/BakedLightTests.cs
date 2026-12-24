using Borealis;
using Borealis.Features;
using BorealisTests.Headless;
using LightProbeVolume = Borealis.LightProbeVolume;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// Baked lights, binned as native's <c>CLightBinnerStandard</c> bins them: after the dynamic ones, reached through the
/// bake index mapping, with shadow maps only when their shadows are mixed.
/// </summary>
// Frames go through Borealis's ShadowMapper, whose cache and frame counter are static
[TestClass]
[DoNotParallelize]
public class BakedLightTests
{
	static LightObject Light( RenderWorld world, float x, bool baked, int bakeIndex = -1, bool mixed = false )
	{
		var light = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( x, 0, 0 ) ) ) { Radius = 50, Baked = baked, BakeIndex = bakeIndex, MixedShadows = mixed };
		world.Add( light );
		return light;
	}

	[TestMethod]
	public void BakedLightsFollowDynamicOnes()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;

		// A baked light nearer than both dynamic ones, which would sort first by importance
		var baked = Light( world, 60, baked: true, bakeIndex: 7 );
		var near = Light( world, 100, baked: false );
		var far = Light( world, 300, baked: false, bakeIndex: 2 );

		using var system = new RenderSystem();
		CollectAndPrepare( system, world, LookingDownX() );
		var binner = system.GetFeature<LightBinnerFeature>();

		Assert.AreEqual( 3, binner.Count );
		Assert.AreEqual( 2, binner.DynamicCount );
		Assert.AreEqual( 1, binner.BakedCount );
		CollectionAssert.AreEqual( new[] { near, far, baked }, binner.PackedLights.ToArray() );

		// Each bake index to where its light was packed - a dynamic light's too - and every other index to the dummy
		// light after them, which is black
		var mapping = binner.BakedIndexMapping;
		Assert.AreEqual( 256, mapping.Length );
		Assert.AreEqual( 2, mapping[7] );
		Assert.AreEqual( 1, mapping[2] );

		var uploaded = binner.UploadedLights;
		Assert.AreEqual( 4, uploaded.Length, "the lights and the dummy" );
		Assert.AreEqual( 3, mapping[0] );
		Assert.AreEqual( 3, mapping[255] );
		Assert.AreEqual( default, uploaded[3] );
	}

	[TestMethod]
	public void SunWithABakeIndexIsPackedAfterTheLights()
	{
		var world = new RenderWorld();
		Light( world, 100, baked: true, bakeIndex: 1 );

		var sun = new LightBinnerFeature.GpuLight { Type = 2, Radius = float.MaxValue };
		world.Lighting.SunBakeIndex = 0;
		world.Lighting.SunBaked = sun;

		using var system = new RenderSystem();
		CollectAndPrepare( system, world, LookingDownX() );
		var binner = system.GetFeature<LightBinnerFeature>();

		// The light, the sun, then the dummy
		var uploaded = binner.UploadedLights;
		Assert.AreEqual( 3, uploaded.Length );
		Assert.AreEqual( 0, binner.BakedIndexMapping[1] );
		Assert.AreEqual( 1, binner.BakedIndexMapping[0] );
		Assert.AreEqual( sun, uploaded[1] );
		Assert.AreEqual( 2, binner.BakedIndexMapping[2] );
	}

	/// <summary>
	/// A baked light's shadows are in its lightmaps unless they're mixed - native's <c>LIGHTTYPE_FLAGS_MIXED_SHADOWS</c>,
	/// Hammer's stationary lights - so only a dynamic or mixed light renders a shadow map.
	/// </summary>
	[TestMethod]
	public void OnlyMixedBakedLightsRenderShadowMaps()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		world.Add( new MeshObject( null, new Transform( new Vector3( 100, 0, -20 ) ) ) { LocalBounds = UnitBox } );

		Light( world, 100, baked: true );
		var mixed = Light( world, 100.5f, baked: true, mixed: true );

		using var system = new RenderSystem();
		Borealis.Shadows.ShadowMapper.ResetCache();
		CollectAndPrepare( system, world, LookingDownX() );

		Assert.AreEqual( 6, system.ShadowMaps.Passes.Length, "the mixed light's cube faces only" );

		var binner = system.GetFeature<LightBinnerFeature>();
		var packed = binner.PackedLights;
		for ( int i = 0; i < packed.Length; i++ )
		{
			var expected = packed[i] == mixed ? 0u : 0xFFFFFFFF;
			Assert.AreEqual( expected, binner.PackedGpuLights[i].ShadowMapIndex, $"light {i}" );
		}
	}

	/// <summary>
	/// A hidden light (Hammer's worklight while it's off) lights nothing and renders no shadow map, as native's binner
	/// skips a light whose rendering is off.
	/// </summary>
	[TestMethod]
	public void HiddenLightsAreNotBinned()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		world.Add( new MeshObject( null, new Transform( new Vector3( 100, 0, -20 ) ) ) { LocalBounds = UnitBox } );

		var shown = Light( world, 100, baked: false );
		var hidden = Light( world, 100.5f, baked: false );
		hidden.Visible = false;

		using var system = new RenderSystem();
		Borealis.Shadows.ShadowMapper.ResetCache();
		CollectAndPrepare( system, world, LookingDownX() );

		var binner = system.GetFeature<LightBinnerFeature>();
		CollectionAssert.AreEqual( new[] { shown }, binner.PackedLights.ToArray() );
		Assert.AreEqual( 6, system.ShadowMaps.Passes.Length, "the shown light's cube faces only" );

		hidden.Visible = true;
		CollectAndPrepare( system, world, LookingDownX() );
		Assert.AreEqual( 2, binner.Count );
	}

	/// <summary>
	/// A mixed light's static shadows are in its lightmaps too, so its shadow map holds only what moves - as
	/// <c>ShadowMapper.FindOrCreateShadowMaps</c> excludes <c>StaticObject</c> for a baked light. A dynamic light casts both.
	/// </summary>
	[TestMethod]
	public void MixedLightsLeaveStaticCastersOut()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var fixedBox = new MeshObject( null, new Transform( new Vector3( 100, 0, -20 ) ) ) { LocalBounds = UnitBox, IsStatic = true };
		var movingBox = new MeshObject( null, new Transform( new Vector3( 100, 0, 20 ) ) ) { LocalBounds = UnitBox };
		world.Add( fixedBox );
		world.Add( movingBox );
		var light = Light( world, 100, baked: true, mixed: true );

		using var system = new RenderSystem();
		var mesh = system.GetFeature<MeshRenderFeature>();

		Borealis.Shadows.ShadowMapper.ResetCache();
		CollectAndPrepare( system, world, LookingDownX() );
		var drawn = system.ShadowMaps.Passes.ToArray().SelectMany( p => p.Visible( mesh ) ).ToList();
		CollectionAssert.Contains( drawn, movingBox.Index );
		CollectionAssert.DoesNotContain( drawn, fixedBox.Index, "its shadow is baked" );

		light.Baked = false;
		light.MixedShadows = false;
		Borealis.Shadows.ShadowMapper.ResetCache();
		CollectAndPrepare( system, world, LookingDownX() );
		drawn = system.ShadowMaps.Passes.ToArray().SelectMany( p => p.Visible( mesh ) ).ToList();
		CollectionAssert.Contains( drawn, movingBox.Index );
		CollectionAssert.Contains( drawn, fixedBox.Index );
	}

	static LightProbeVolume Volume( Vector3 position, float size, int priority = 0, uint group = 0 ) => new()
	{
		Transform = new Transform( position ),
		BoxMins = new Vector3( -size ),
		BoxMaxs = new Vector3( size ),
		RenderPriority = priority,
		LightGroups = [group],
		Attributes = new HeadlessParameters(),
	};

	/// <summary>
	/// An object is lit from one light probe volume, as <c>CLightBinner2::ChooseLightProbeVolume</c> picks it: one containing its
	/// origin over one that doesn't, then the higher priority, then the nearest; one that doesn't contain it must touch its bounds.
	/// </summary>
	[TestMethod]
	public void LightProbeVolumeIsChosenAsNativeChoosesIt()
	{
		var outdoor = Volume( Vector3.Zero, 100 );
		var indoor = Volume( new Vector3( 50, 0, 0 ), 20, priority: 1 );
		var away = Volume( new Vector3( 300, 0, 0 ), 50 );
		var volumes = new System.Collections.Generic.List<LightProbeVolume> { outdoor, indoor, away };

		static Vector3 At( float x ) => new( x, 0, 0 );
		var small = new Vector3( 1 );

		Assert.AreEqual( 0, LightProbeVolume.Choose( volumes, At( 0 ), At( 0 ), small, 0 ), "inside only the outdoor one" );
		Assert.AreEqual( 1, LightProbeVolume.Choose( volumes, At( 50 ), At( 50 ), small, 0 ), "inside both: the higher priority" );
		Assert.AreEqual( 2, LightProbeVolume.Choose( volumes, At( 245 ), At( 245 ), new Vector3( 10 ), 0 ), "inside none: the nearest it touches" );
		Assert.AreEqual( -1, LightProbeVolume.Choose( volumes, At( 200 ), At( 200 ), small, 0 ), "inside none, touching none" );
		Assert.AreEqual( -1, LightProbeVolume.Choose( volumes, At( 0 ), At( 0 ), small, 7 ), "none lights its light group" );
		outdoor.LightGroups = [];
		Assert.AreEqual( 0, LightProbeVolume.Choose( volumes, At( 0 ), At( 0 ), small, 7 ), "a managed volume with no group lights every group" );
		outdoor.LightGroups = [0];

		// An object the map compiler bound to a volume takes it wherever it is (ChooseLightProbeVolume's handshake map)
		away.Handshake = 42;
		Assert.AreEqual( 2, LightProbeVolume.Choose( volumes, At( 0 ), At( 0 ), small, 0, handshake: 42 ), "bound to the far one" );
		Assert.AreEqual( 0, LightProbeVolume.Choose( volumes, At( 0 ), At( 0 ), small, 0, handshake: 7 ), "bound to none there is: by position" );

		// A volume that isn't rendering, or has no constants, lights nothing
		outdoor.Enabled = false;
		Assert.AreEqual( -1, LightProbeVolume.Choose( volumes, At( 0 ), At( 0 ), small, 0 ) );
		outdoor.Enabled = true;
		outdoor.Attributes = null;
		Assert.AreEqual( -1, LightProbeVolume.Choose( volumes, At( 0 ), At( 0 ), small, 0 ) );
		Assert.AreEqual( 0, LightProbeVolume.Choose( volumes, new BBox( -small, small ) ), "static geometry can be grouped before GPU upload" );
	}

	/// <summary>
	/// An extra world's volume (<see cref="LightProbeVolume.SubWorld"/>) lights objects only in views that draw that world, as
	/// native's binner takes the volumes of the worlds a view renders; the cache key follows what the view shows.
	/// </summary>
	[TestMethod]
	public void ExtraWorldVolumesLightOnlyViewsDrawingThem()
	{
		var own = Volume( new Vector3( 500, 0, 0 ), 600 );
		var extra = Volume( Vector3.Zero, 50, priority: 1 );
		extra.SubWorld = 2;
		var volumes = new System.Collections.Generic.List<LightProbeVolume> { own, extra };
		var small = new Vector3( 1 );

		Assert.AreEqual( 1, LightProbeVolume.Choose( volumes, Vector3.Zero, Vector3.Zero, small, 0, subWorlds: 0b10 ), "drawn: the extra world's" );
		Assert.AreEqual( 0, LightProbeVolume.Choose( volumes, Vector3.Zero, Vector3.Zero, small, 0, subWorlds: 0b01 ), "not drawn: the world's own" );
		Assert.AreNotEqual( LightProbeVolume.Key( volumes, 0b10 ), LightProbeVolume.Key( volumes, 0b01 ) );

		extra.Handshake = 5;
		Assert.AreEqual( 0, LightProbeVolume.Choose( volumes, Vector3.Zero, Vector3.Zero, small, 0, handshake: 5, subWorlds: 0 ), "bound to one not drawn: by position" );
	}

	/// <summary>
	/// Only objects that need a probe get one, in the main view, and objects in different volumes draw in different runs.
	/// </summary>
	[TestMethod]
	public void ObjectsThatNeedAProbeDrawWithTheirVolume()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var near = Volume( new Vector3( 20, 0, 0 ), 5 );
		var far = Volume( new Vector3( 40, 0, 0 ), 5 );
		world.LightProbeVolumes.Add( near );
		world.LightProbeVolumes.Add( far );

		var mesh = TestMesh( false );
		var inNear = new MeshObject( mesh, new Transform( new Vector3( 20, 0, 0 ) ) ) { NeedsLightProbe = true };
		var inFar = new MeshObject( mesh, new Transform( new Vector3( 40, 0, 0 ) ) ) { NeedsLightProbe = true };
		var unlit = new MeshObject( mesh, new Transform( new Vector3( 20, 2, 0 ) ) );
		world.Add( inNear );
		world.Add( inFar );
		world.Add( unlit );

		using var system = new RenderSystem();
		CollectAndPrepare( system, world, LookingDownX() );
		var feature = system.GetFeature<MeshRenderFeature>();

		Assert.AreSame( near.Attributes, feature.ProbeFor( inNear ) );
		Assert.AreSame( far.Attributes, feature.ProbeFor( inFar ) );
		Assert.IsNull( feature.ProbeFor( unlit ) );

		var runs = feature.RunsFor( system.MainPass ).Opaque;
		Assert.AreEqual( 3, runs.Count, "one run per volume, and one without" );
		Assert.AreEqual( 1, runs.Count( r => r.Probe == near.Attributes ) );
		Assert.AreEqual( 1, runs.Count( r => r.Probe == far.Attributes ) );

		// The choice is kept between frames, and made again when an object moves or a volume changes
		inNear.Transform = new Transform( new Vector3( 40, 1, 0 ) );
		CollectAndPrepare( system, world, LookingDownX() );
		Assert.AreSame( far.Attributes, feature.ProbeFor( inNear ) );

		far.Enabled = false;
		CollectAndPrepare( system, world, LookingDownX() );
		Assert.IsNull( feature.ProbeFor( inNear ) );
		Assert.IsNull( feature.ProbeFor( inFar ) );
	}

	/// <summary>
	/// A mesh asks for a probe its object's engine flags miss (<see cref="RenderMesh.NeedsUnflaggedLightProbe"/>) when an
	/// unbaked draw at any LOD has a material that needs one the engine doesn't flag (a legacy prop's): not for a draw lit
	/// from a lightmap or a vertex stream, nor a material the engine flags itself; a variant overriding the material answers
	/// for its own. The object asking for one draws with the volume around it, and with none where no volume holds it.
	/// </summary>
	[TestMethod]
	public void LegacyMaterialDrawsAskForAProbeTheEngineMisses()
	{
		using var legacy = new HeadlessMaterial( "legacy prop", "shaders/complex.shader" ) { UnflaggedLightProbe = true };
		using var flagged = new HeadlessMaterial( "flagged", "shaders/standard.shader" );
		RenderMesh Mesh( GpuMaterial material, bool lightmapped = false, bool vertexLit = false ) =>
			new( UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, flagged )], [new RenderMesh.Draw( 0, 1, 0, 36, 24, 0, material, Lightmapped: lightmapped ) { VertexLit = vertexLit }]], [0, 100] );

		var prop = Mesh( legacy );
		Assert.IsTrue( prop.NeedsUnflaggedLightProbe, "a legacy prop's draw, at its second LOD" );
		Assert.IsFalse( Mesh( legacy, lightmapped: true ).NeedsUnflaggedLightProbe, "lit from a lightmap" );
		Assert.IsFalse( Mesh( legacy, vertexLit: true ).NeedsUnflaggedLightProbe, "lit from a vertex stream" );
		Assert.IsFalse( Mesh( flagged ).NeedsUnflaggedLightProbe, "a material the engine's flags cover" );

		// A material override: the variant's draws are its materials'
		Assert.IsFalse( prop.WithDraws( [new RenderMesh.DrawState( 0, 1, flagged, true, false, false )] ).NeedsUnflaggedLightProbe, "overridden with a flagged material" );
		Assert.IsTrue( Mesh( flagged ).WithDraws( [new RenderMesh.DrawState( 0, 1, legacy, true, false, false )] ).NeedsUnflaggedLightProbe, "overridden with a legacy material" );
		Assert.IsFalse( prop.WithDraws( [new RenderMesh.DrawState( 0, 1, legacy, true, false, false, Lightmapped: true )] ).NeedsUnflaggedLightProbe, "an override lit from a lightmap" );
		Assert.IsFalse( Mesh( legacy, vertexLit: true ).WithDraws( [new RenderMesh.DrawState( 0, 1, flagged, true, false, false )] ).WithDraws( [new RenderMesh.DrawState( 0, 1, legacy, true, false, false )] ).NeedsUnflaggedLightProbe, "a vertex stream stays with the draw" );

		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var volume = Volume( new Vector3( 20, 0, 0 ), 5 );
		world.LightProbeVolumes.Add( volume );
		var inside = new MeshObject( prop, new Transform( new Vector3( 20, 0, 0 ) ) ) { NeedsLightProbe = prop.NeedsUnflaggedLightProbe };
		var outside = new MeshObject( prop, new Transform( new Vector3( 60, 0, 0 ) ) ) { NeedsLightProbe = prop.NeedsUnflaggedLightProbe };
		world.Add( inside );
		world.Add( outside );

		using var system = new RenderSystem();
		CollectAndPrepare( system, world, LookingDownX() );
		var feature = system.GetFeature<MeshRenderFeature>();
		Assert.AreSame( volume.Attributes, feature.ProbeFor( inside ), "lit from the volume around it" );
		Assert.IsNull( feature.ProbeFor( outside ), "no volume holds it" );
	}

	/// <summary>
	/// In a mesh lit from a probe volume (here because its legacy draw needs one the engine's flags miss), a draw whose light
	/// is baked into a vertex stream reads no probe; the other draw of the same mesh is lit from the volume.
	/// </summary>
	[TestMethod]
	public void VertexLitDrawsOfAProbeLitMeshReadNoProbe()
	{
		using var legacy = new HeadlessMaterial( "legacy prop", "shaders/complex.shader" ) { UnflaggedLightProbe = true };
		using var baked = new HeadlessMaterial( "vertex lit prop", "shaders/complex.shader" ) { UnflaggedLightProbe = true };
		var mesh = new RenderMesh( new HeadlessMesh( "two draws" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, legacy ), new RenderMesh.Draw( 0, 1, 0, 36, 24, 0, baked ) { VertexLit = true }]] );
		Assert.IsTrue( mesh.NeedsUnflaggedLightProbe, "the unbaked draw asks for a probe" );

		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var volume = Volume( new Vector3( 30, 0, 0 ), 10 );
		world.LightProbeVolumes.Add( volume );
		world.Add( new MeshObject( mesh, new Transform( new Vector3( 30, 0, 0 ) ) ) { NeedsLightProbe = mesh.NeedsUnflaggedLightProbe } );

		using var target = ViewTarget.Create( new Vector2Int( 320, 240 ) );
		using var system = new RenderSystem();
		using var frame = HeadlessRenderHost.Headless.Capture();
		RenderHost.Current.NextFrame();
		system.Render( world, LookingDownX(), target );

		var forward = frame.Commands.Where( c => c.IsDraw && c.In( "Opaque Forward" ) ).ToList();
		Assert.IsTrue( forward.Any( c => c.Material == legacy ) && forward.Any( c => c.Material == baked ), "both draws are drawn" );
		Assert.IsTrue( forward.Where( c => c.Material == legacy ).All( c => c.Lighting == volume.Attributes ), "the unbaked draw reads the volume" );
		Assert.IsTrue( forward.Where( c => c.Material == baked ).All( c => c.Lighting is null ), "the vertex-lit draw reads no probe" );
	}
}
