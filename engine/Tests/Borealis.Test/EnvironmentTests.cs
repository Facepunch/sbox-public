using Borealis;
using Borealis.Features;
using Borealis.Gpu;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BorealisTests;

/// <summary>
/// Environment map probes and fog: packed the way native's light binner and rendering pipeline pack them.
/// </summary>
// Frames go through Borealis's ShadowMapper, whose cache and frame counter are static: one test's frame
// can't run in the middle of another's
[TestClass]
[DoNotParallelize]
public class EnvironmentTests
{
	[TestMethod]
	public void EnvMapLayout()
	{
		LightBinnerFeature.GpuEnvMap.ValidateLayout();
	}

	static Vector3 ToLocal( in LightBinnerFeature.GpuEnvMap environmentMap, Vector3 point )
	{
		var position = new Vector4( point, 1 );
		return new( Vector4.Dot( environmentMap.Row0, position ), Vector4.Dot( environmentMap.Row1, position ), Vector4.Dot( environmentMap.Row2, position ) );
	}

	/// <summary>
	/// World to probe space undoes the probe's rotation and position, and multiplies by its scale rather than dividing it out,
	/// as native's <c>InverseTR</c> of the probe's matrix does - it transposes it as a rotation. Priority is offset and flipped so
	/// higher sorts first.
	/// </summary>
	[TestMethod]
	public void EnvMapPacking()
	{
		var bounds = new BBox( new Vector3( -10, -20, -30 ), new Vector3( 10, 20, 30 ) );
		var probe = new EnvMapObject( null, bounds, new Transform( new Vector3( 100, 0, 0 ), Rotation.FromYaw( 90 ), 5 ) )
		{
			Tint = new Color( 0.5f, 0.25f, 1 ),
			Feathering = 3,
			Priority = 5,
		};

		var packed = LightBinnerFeature.Pack( probe );

		// Yawed 90 degrees, the probe's forward is world +y, and its scale of 5 divides (native's MatrixInvert: the inverse
		// for a uniform scale)
		var local = ToLocal( packed, new Vector3( 100, 50, 0 ) );
		Assert.AreEqual( 10, local.x, 1e-3, "along its forward" );
		Assert.AreEqual( 0, local.y, 1e-3 );
		Assert.AreEqual( 0, local.z, 1e-3 );
		Assert.AreEqual( 0, ToLocal( packed, new Vector3( 100, 0, 0 ) ).Length, 1e-3, "its position is its origin" );
		Assert.AreEqual( 2, ToLocal( packed, new Vector3( 100, 10, 0 ) ).Length, 1e-3, "and its scale divides" );

		// A map's probes have a scale of -1, which turns their local space inside out, as native's does
		var mapProbe = new EnvMapObject( null, bounds, new Transform( new Vector3( 100, 0, 0 ), Rotation.Identity, -1 ) );
		var inverted = ToLocal( LightBinnerFeature.Pack( mapProbe ), new Vector3( 110, 20, -30 ) );
		Assert.AreEqual( new Vector3( -10, -20, 30 ), inverted );

		Assert.AreEqual( new Vector4( -10, -20, -30, 0 ), packed.BoxMins );
		Assert.AreEqual( new Vector4( 10, 20, 30, 0 ), packed.BoxMaxs );
		Assert.AreEqual( new Vector4( 0.5f, 0.25f, 1, 3 ), packed.Color, "tint, and feathering in w" );
		Assert.AreEqual( 19995u, packed.Priority );
	}

	/// <summary>
	/// More probes in view than a view packs (256): every one is ranked before the cut, so a high priority probe seen last
	/// is packed first and the lowest priority ones are dropped, counted.
	/// </summary>
	[TestMethod]
	public void EnvMapPriorityBeforeTheCap()
	{
		var world = new RenderWorld();
		var bounds = new BBox( new Vector3( -50 ), new Vector3( 50 ) );
		var plain = new List<EnvMapObject>();
		for ( int i = 0; i < 300; i++ )
		{
			var probe = new EnvMapObject( null, bounds, new Transform( new Vector3( 200, i % 20 * 5 - 50, i / 20 * 5 - 35 ) ) );
			plain.Add( probe );
			world.Add( probe );
		}

		var low = new EnvMapObject( null, bounds, new Transform( new Vector3( 200, 0, 0 ) ) ) { Priority = -1 };
		var important = new EnvMapObject( null, bounds, new Transform( new Vector3( 200, 0, 0 ) ) ) { Priority = 5 };
		world.Add( low );
		world.Add( important );

		var view = new RenderView { FieldOfView = 90, ZNear = 1, ZFar = 1000, Viewport = new Rect( 0, 0, 1000, 1000 ) };
		view.Update();

		using var system = new RenderSystem();
		var stats = new RenderStats();
		system.Collect( world, view, ref stats );
		system.Prepare( world, view );

		var binner = system.GetFeature<LightBinnerFeature>();
		var packed = binner.PackedEnvMaps.ToArray();
		Assert.AreEqual( 256, packed.Length );
		Assert.AreSame( important, packed[0], "the highest priority probe, seen last, is packed first" );
		Assert.IsFalse( packed.Contains( low ), "the lowest priority probe is dropped" );
		Assert.AreEqual( 46, binner.EnvMapsDropped );
		Assert.IsTrue( packed[1..].All( plain.Contains ), "then 255 of the equal ones" );
	}

	/// <summary>
	/// A switched off probe (<c>SceneCubemap.RenderingEnabled</c>) isn't ranked: the highest priority one, switched off, takes
	/// no place under the cap and isn't counted as dropped, with more probes on than the cap; switched on it's packed first,
	/// and off again it's left out again.
	/// </summary>
	[TestMethod]
	public void ASwitchedOffProbeTakesNoPlaceUnderTheCap()
	{
		var world = new RenderWorld();
		var bounds = new BBox( new Vector3( -50 ), new Vector3( 50 ) );
		for ( int i = 0; i < 300; i++ )
			world.Add( new EnvMapObject( null, bounds, new Transform( new Vector3( 200, i % 20 * 5 - 50, i / 20 * 5 - 35 ) ) ) );

		var next = new EnvMapObject( null, bounds, new Transform( new Vector3( 200, 0, 0 ) ) ) { Priority = 4 };
		var off = new EnvMapObject( null, bounds, new Transform( new Vector3( 200, 0, 0 ) ) ) { Priority = 5, Visible = false };
		world.Add( next );
		world.Add( off );

		var view = new RenderView { FieldOfView = 90, ZNear = 1, ZFar = 1000, Viewport = new Rect( 0, 0, 1000, 1000 ) };
		view.Update();
		using var system = new RenderSystem();
		var binner = system.GetFeature<LightBinnerFeature>();

		void Pack( EnvMapObject first, bool packsOff, int dropped, string what )
		{
			var stats = new RenderStats();
			system.Collect( world, view, ref stats );
			system.Prepare( world, view );
			var packed = binner.PackedEnvMaps.ToArray();
			Assert.AreEqual( 256, packed.Length, what );
			Assert.AreSame( first, packed[0], what );
			Assert.AreEqual( packsOff, packed.Contains( off ), what );
			Assert.IsTrue( packed.Contains( next ), what );
			Assert.AreEqual( dropped, binner.EnvMapsDropped, what );
		}

		Pack( next, false, 301 - 256, "switched off: the next highest is packed first, and the off one isn't dropped" );
		off.Visible = true;
		Pack( off, true, 302 - 256, "switched on: packed first" );
		off.Visible = false;
		Pack( next, false, 301 - 256, "and off again" );
	}

	/// <summary>
	/// Old shaders compare the entire projection word. Hardening must never change it.
	/// </summary>
	[TestMethod]
	public void EnvMapProjectionStaysCompatibleWithShippedShaders()
	{
		const uint hardening = (uint)EnvMapFlags.ContactHardening;
		var probe = new EnvMapObject( null, new BBox( new Vector3( -10 ), new Vector3( 10 ) ), new Transform( Vector3.Zero ) );
		Assert.AreEqual( 0u, probe.Packed.Projection );
		Assert.AreEqual( hardening, probe.Packed.Flags, "box, hardened by default" );
		probe.Projection = EnvMapProjection.Sphere;
		Assert.AreEqual( 1u, probe.Packed.Projection, "old shaders still see a sphere" );
		Assert.AreEqual( hardening, probe.Packed.Flags );
		probe.ContactHardening = false;
		Assert.AreEqual( 1u, probe.Packed.Projection );
		Assert.AreEqual( 0u, probe.Packed.Flags, "repacked without hardening" );
	}

	/// <summary>
	/// Probes blend in native's order: highest priority first, then smallest. Lights sharing the binner
	/// aren't disturbed.
	/// </summary>
	[TestMethod]
	public void EnvMapOrder()
	{
		var world = new RenderWorld();
		var big = new EnvMapObject( null, new BBox( new Vector3( -500 ), new Vector3( 500 ) ), new Transform( new Vector3( 100, 0, 0 ) ) );
		var small = new EnvMapObject( null, new BBox( new Vector3( -50 ), new Vector3( 50 ) ), new Transform( new Vector3( 100, 0, 0 ) ) );
		var important = new EnvMapObject( null, new BBox( new Vector3( -500 ), new Vector3( 500 ) ), new Transform( new Vector3( 100, 0, 0 ) ) ) { Priority = 1 };
		world.Add( big );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50, CastShadows = false } );
		world.Add( small );
		world.Add( important );

		var view = new RenderView { FieldOfView = 90, ZNear = 1, ZFar = 1000, Viewport = new Rect( 0, 0, 1000, 1000 ) };
		view.Update();

		using var system = new RenderSystem();
		var stats = new RenderStats();
		system.Collect( world, view, ref stats );
		system.Prepare( world, view );

		var binner = system.GetFeature<LightBinnerFeature>();
		CollectionAssert.AreEqual( new[] { important, small, big }, binner.PackedEnvMaps.ToArray() );
		Assert.AreEqual( 1, binner.Count, "the light is still binned" );
	}

	/// <summary>
	/// Native's <c>SetupGradientFog</c>: a normalised distance and height ramp, culled before the start
	/// distance and above the end height. Off, its culling params reject every pixel.
	/// </summary>
	[TestMethod]
	public void GradientFogConstants()
	{
		var vr = new ViewEnvironment.ViewConstantsVRData();
		ViewEnvironment.SetupGradientFog( ref vr, new GradientFogSettings
		{
			Enabled = true,
			StartDistance = 100,
			EndDistance = 1100,
			StartHeight = 0,
			EndHeight = 200,
			MaximumOpacity = 0.75f,
			DistanceFalloffExponent = 2,
			VerticalFalloffExponent = 3,
			Color = new Color( 1, 0.5f, 0.25f, 0.5f ),
		} );

		Assert.AreEqual( 1, vr.GradientFogEnabled );
		Assert.AreEqual( new Vector4( -0.1f, 1, 0.001f, -0.005f ), vr.GradientFogBiasAndScale );
		Assert.AreEqual( new Vector4( 2, 3, 0, 0 ), vr.GradientFogExponent );
		Assert.AreEqual( new Vector4( 10000, 200, 0, 0 ), vr.GradientFogCullingParams );
		Assert.AreEqual( new Vector4( 0.5f, 0.25f, 0.125f, 0.75f ), vr.GradientFogColorOpacity, "color scaled by its alpha, opacity in w" );

		vr = new ViewEnvironment.ViewConstantsVRData();
		ViewEnvironment.SetupGradientFog( ref vr, default );
		Assert.AreEqual( 0, vr.GradientFogEnabled );
		Assert.AreEqual( new Vector4( float.PositiveInfinity, float.NegativeInfinity, 0, 0 ), vr.GradientFogCullingParams );
	}

	/// <summary>
	/// The host's volumetric fog setting (<c>r_enable_volume_fog</c>): off, a scene with fog volumes runs none of the fog's
	/// passes, and turned back on, the same render system runs them again.
	/// </summary>
	[TestMethod]
	public void VolumetricFogSettingRemovesItsPasses()
	{
		var world = new RenderWorld();
		world.FogVolumes.Add( new FogVolume { Bounds = new BBox( new Vector3( -4000 ), new Vector3( 4000 ) ), Strength = 0.15f, Exponent = 1 } );
		world.Lighting.VolumetricFog.Enabled = true;
		world.Lighting.VolumetricFog.Scattering = 1;
		using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
		using var system = new RenderSystem();

		int FogDispatches()
		{
			using var frame = HeadlessRenderHost.Headless.Capture();
			RenderHost.Current.NextFrame();
			system.Render( world, TestScenes.LookingDownX(), target );
			return frame.Commands.Count( c => c.Op == Headless.GpuOp.Dispatch && c.In( "VolumetricFog" ) );
		}

		try
		{
			Assert.IsTrue( FogDispatches() > 0, "on, the fog's passes run" );
			Assert.IsTrue( system.Fog.Active );

			HeadlessRenderHost.VolumetricFogOn = false;
			Assert.AreEqual( 0, FogDispatches(), "off, none of them run" );
			Assert.IsFalse( system.Fog.Active, "and views bind no fog volume" );
			Assert.AreSame( VolumetricFog.OpaqueBlack, system.Fog.FogVolumeTexture );

			HeadlessRenderHost.VolumetricFogOn = true;
			Assert.IsTrue( FogDispatches() > 0, "back on, they run again" );
		}
		finally
		{
			HeadlessRenderHost.VolumetricFogOn = true;
		}
	}

	/// <summary>
	/// The fog's froxels follow the host's (the fog quality's <c>volume_fog_*</c>): native's defaults, then High's, then Low's
	/// with its width rounded down to whole thread groups, each made at that size (a frame to start scattering again, as
	/// when the fog's volumes are first made) and running the fog.
	/// </summary>
	[TestMethod]
	public void VolumetricFogTakesTheHostsFroxels()
	{
		var world = new RenderWorld();
		world.FogVolumes.Add( new FogVolume { Bounds = new BBox( new Vector3( -4000 ), new Vector3( 4000 ) ), Strength = 0.15f, Exponent = 1 } );
		world.Lighting.VolumetricFog.Enabled = true;
		world.Lighting.VolumetricFog.Scattering = 1;
		using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
		using var system = new RenderSystem();

		int FogDispatches()
		{
			using var frame = HeadlessRenderHost.Headless.Capture();
			RenderHost.Current.NextFrame();
			system.Render( world, TestScenes.LookingDownX(), target );
			return frame.Commands.Count( c => c.Op == Headless.GpuOp.Dispatch && c.In( "VolumetricFog" ) );
		}

		try
		{
			FogDispatches();
			Assert.IsTrue( FogDispatches() > 0 );
			Assert.AreEqual( new Vector3Int( 240, 160, 64 ), system.Fog.Size, "native's defaults" );
			Assert.AreEqual( new Vector2Int( 240, 160 ), system.Fog.FogVolumeTexture.Size );

			HeadlessRenderHost.FogSize = new Vector3Int( 192, 128, 64 );
			FogDispatches();
			Assert.IsTrue( FogDispatches() > 0 );
			Assert.AreEqual( new Vector3Int( 192, 128, 64 ), system.Fog.Size, "High's" );
			Assert.AreEqual( new Vector2Int( 192, 128 ), system.Fog.FogVolumeTexture.Size, "its volumes made again at that size" );

			HeadlessRenderHost.FogSize = new Vector3Int( 60, 40, 32 );
			FogDispatches();
			Assert.IsTrue( FogDispatches() > 0 );
			Assert.AreEqual( new Vector3Int( 56, 40, 32 ), system.Fog.Size, "Low's, its width a whole number of 8 wide groups" );
			Assert.AreEqual( new Vector2Int( 56, 40 ), system.Fog.FogVolumeTexture.Size );
		}
		finally
		{
			HeadlessRenderHost.FogSize = VolumetricFog.DefaultSize;
		}
	}

	/// <summary>
	/// A fog with nothing to scatter (no volumes, or no scattering) stops: views read opaque black, and its history is
	/// dropped. Back within <see cref="VolumetricFog.IdleFramesBeforeRelease"/> frames it keeps its volumes, cleared before
	/// they're read again (the integrated fog to opaque black, alpha 1, no extinction); idle that long it lets them go and
	/// makes them again on return, at the host's size then. Its first frame scatters with the settings' anisotropy and
	/// scattering.
	/// </summary>
	[TestMethod]
	public void IdleVolumetricFogDropsItsHistoryThenItsVolumes()
	{
		var volume = new FogVolume { Bounds = new BBox( new Vector3( -4000 ), new Vector3( 4000 ) ), Strength = 0.15f, Exponent = 1 };
		var world = new RenderWorld();
		world.FogVolumes.Add( volume );
		var settings = world.Lighting.VolumetricFog;
		settings.Enabled = true;
		settings.Scattering = 1;
		settings.Anisotropy = -0.4f;
		using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
		using var system = new RenderSystem();
		var device = HeadlessRenderHost.Headless;
		var fog = system.Fog;
		var cleared = new List<(GpuTexture Texture, Color Color)>();
		using var watch = device.WatchClears( cleared );

		int Frames( int count )
		{
			var dispatches = 0;
			for ( int i = 0; i < count; i++ )
			{
				using var frame = device.Capture();
				RenderHost.Current.NextFrame();
				system.Render( world, TestScenes.LookingDownX(), target );
				dispatches += frame.Commands.Count( c => c.Op == Headless.GpuOp.Dispatch && c.In( "VolumetricFog" ) );
			}

			return dispatches;
		}

		// Its volumes cleared since the last look: the integrated fog to opaque black, the rest to nothing
		void ClearedForUse( string when )
		{
			var clears = cleared.Where( c => c.Texture is Headless.HeadlessTexture { Name: var name } && name.Contains( "fog_rt" ) ).ToList();
			cleared.Clear();
			Assert.IsTrue( clears.Contains( (fog.Volume, Color.Black) ), $"{when}: the integrated fog cleared to opaque black" );
			Assert.AreEqual( 4, clears.Count, $"{when}: each of its volumes cleared once" );
			Assert.AreEqual( 4, clears.Select( c => c.Texture ).Distinct( ReferenceEqualityComparer.Instance ).Count(), $"{when}: four volumes, none cleared twice in another's place" );
			Assert.AreEqual( 3, clears.Count( c => c.Color == Color.Transparent ), $"{when}: lighting and history to nothing" );
		}

		try
		{
			cleared.Clear();
			Assert.IsTrue( Frames( 1 ) > 0, "fog runs" );
			Assert.AreEqual( (-0.4f, 0.0022f), fog.Scatters, "its first frame scatters with the settings'" );
			ClearedForUse( "first frame" );
			var volumes = fog.Volume;
			Assert.AreSame( volumes, fog.FogVolumeTexture, "views read what it integrated" );
			Frames( 2 );

			// A short while without volumes, then back: the same volumes, their history dropped
			world.FogVolumes.Clear();
			Assert.AreEqual( 0, Frames( 5 ), "nothing to scatter, so no passes" );
			Assert.IsFalse( fog.Active );
			Assert.AreSame( VolumetricFog.OpaqueBlack, fog.FogVolumeTexture, "views read no fog" );
			Assert.AreSame( volumes, fog.Volume, "kept a short while" );
			Assert.IsFalse( ((Headless.HeadlessTexture)volumes).Disposed );

			world.FogVolumes.Add( volume );
			Assert.IsTrue( Frames( 1 ) > 0 );
			Assert.AreSame( volumes, fog.Volume, "the same volumes on return" );
			ClearedForUse( "back after a short while" );

			// No scattering is as idle as no volumes
			settings.Scattering = 0;
			Assert.AreEqual( 0, Frames( 1 ) );
			Assert.AreSame( VolumetricFog.OpaqueBlack, fog.FogVolumeTexture );
			settings.Scattering = 1;
			Assert.IsTrue( Frames( 1 ) > 0 );
			ClearedForUse( "scattering again" );

			// Idle past the release: the volumes go, and come back new, cleared
			world.FogVolumes.Clear();
			Frames( VolumetricFog.IdleFramesBeforeRelease - 1 );
			Assert.AreSame( volumes, fog.Volume, "kept until the last idle frame" );
			Frames( 1 );
			Assert.IsNull( fog.Volume, "let go once idle that long" );
			Assert.IsTrue( ((Headless.HeadlessTexture)volumes).Disposed );

			world.FogVolumes.Add( volume );
			Assert.IsTrue( Frames( 1 ) > 0 );
			Assert.IsNotNull( fog.Volume );
			Assert.AreNotSame( volumes, fog.Volume, "made again" );
			ClearedForUse( "back after the release" );

			// The host's size changed while idle: made again at that size on return
			volumes = fog.Volume;
			world.FogVolumes.Clear();
			Frames( 3 );
			HeadlessRenderHost.FogSize = new Vector3Int( 192, 128, 64 );
			Frames( 2 );
			Assert.AreSame( volumes, fog.Volume, "an idle fog makes nothing at the new size" );
			world.FogVolumes.Add( volume );
			Assert.IsTrue( Frames( 1 ) > 0 );
			Assert.AreEqual( new Vector3Int( 192, 128, 64 ), fog.Size );
			Assert.AreEqual( new Vector2Int( 192, 128 ), fog.Volume.Size, "made again at the host's size" );
			Assert.IsTrue( ((Headless.HeadlessTexture)volumes).Disposed, "the old size's let go" );
			ClearedForUse( "back at a new size" );
			Assert.AreSame( fog.Volume, fog.FogVolumeTexture );
		}
		finally
		{
			HeadlessRenderHost.FogSize = VolumetricFog.DefaultSize;
		}
	}

	/// <summary>
	/// A fog idle long enough to let its volumes go lets its baked fog go too: a bake the scene has since removed isn't kept
	/// alive by a camera that stopped drawing fog.
	/// </summary>
	[TestMethod]
	public void IdleVolumetricFogLetsItsRemovedBakeGo()
	{
		var volume = new FogVolume { Bounds = new BBox( new Vector3( -4000 ), new Vector3( 4000 ) ), Strength = 0.15f, Exponent = 1 };
		var world = new RenderWorld();
		world.FogVolumes.Add( volume );
		var settings = world.Lighting.VolumetricFog;
		settings.Enabled = true;
		settings.Scattering = 1;
		using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
		using var system = new RenderSystem();

		void Frames( int count )
		{
			for ( int i = 0; i < count; i++ )
			{
				RenderHost.Current.NextFrame();
				system.Render( world, TestScenes.LookingDownX(), target );
			}
		}

		[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
		WeakReference DrawWithABake()
		{
			var bake = new Headless.HeadlessTexture( TextureDesc.Volume( 4, 4, 4, TextureFormat.RGBA16161616F ), "Baked fog" );
			settings.BakedIndirectTexture = bake;
			Frames( 2 );
			Assert.IsTrue( system.Fog.Active );
			settings.BakedIndirectTexture = null;
			world.FogVolumes.Clear();
			return new WeakReference( bake );
		}

		var bake = DrawWithABake();
		Frames( VolumetricFog.IdleFramesBeforeRelease );
		Assert.IsNull( system.Fog.Volume, "idle that long, its volumes are let go" );

		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		Assert.IsFalse( bake.IsAlive, "and the removed bake with them" );
	}
}
