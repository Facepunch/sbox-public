using Borealis;
using Borealis.Shadows;
using System.Collections.Generic;
using System.Linq;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// What each light's shadow came to, for the editor's inspector (<see cref="ShadowReport"/>): its map's resolution and how
/// many maps, or why it has none.
/// </summary>
// Frames go through Borealis's ShadowMapper, whose cache and frame counter are static
[TestClass]
[DoNotParallelize]
public class ShadowReportTests
{
	[TestInitialize]
	public void ResetCache() => ShadowMapper.ResetCache();

	[TestMethod]
	public void EachLightSaysWhatItsShadowCameTo()
	{
		var world = new RenderWorld();
		LightObject Add( LightObject light )
		{
			world.Add( light );
			return light;
		}

		var spot = Add( new LightObject( LightObject.LightKind.Spot, new Transform( new Vector3( 20, 0, 0 ) ) ) { Radius = 80, ConeOuter = 45 } );
		var point = Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50 } );
		var tiny = Add( new LightObject( LightObject.LightKind.Spot, new Transform( new Vector3( 900, 0, 0 ) ) ) { Radius = 2, ConeOuter = 45 } );
		var off = Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 30, 0 ) ) ) { Radius = 50, CastShadows = false } );
		var baked = Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, -30, 0 ) ) ) { Radius = 50, Baked = true, BakeIndex = 1 } );
		var lighting = world.Lighting;
		lighting.ExtraSuns.Add( new ExtraSun { Direction = new Vector3( 0, 0, -1 ), Color = Color.White, Shadows = true } );
		lighting.ExtraSuns.Add( new ExtraSun { Direction = new Vector3( 1, 0, -1 ), Color = Color.White } );

		using var system = new RenderSystem();
		CollectPrepareSubmit( system, world, LookingDownX() );

		Assert.IsTrue( spot.ShadowReport.Read() is { Resolution: > 0, Maps: 1, Denied: ShadowDenial.None }, $"spot {spot.ShadowReport}" );
		Assert.IsTrue( point.ShadowReport.Read() is { Resolution: > 0, Maps: 6 }, "a point light's cube" );
		Assert.AreEqual( ShadowDenial.TooSmall, tiny.ShadowReport.Read().Denied );
		Assert.AreEqual( 0, tiny.ShadowReport.Read().Resolution );
		Assert.AreEqual( ShadowDenial.Off, off.ShadowReport.Read().Denied );
		Assert.AreEqual( ShadowDenial.Baked, baked.ShadowReport.Read().Denied );
		Assert.IsTrue( lighting.SunShadowReport.Read() is { Resolution: > 0, Maps: > 0 }, "the sun's cascades" );
		Assert.IsTrue( lighting.ExtraSunShadowReports[0].Read() is { Resolution: > 0, Maps: 1 }, "an extra sun's one map" );
		Assert.AreEqual( ShadowDenial.Off, lighting.ExtraSunShadowReports[1].Read().Denied );

		// One shadow a view: the light bigger on screen keeps it
		var max = RenderHost.Current.Shadows.MaxShadows;
		RenderHost.Current.Shadows.MaxShadows = 1;
		try
		{
			CollectPrepareSubmit( system, world, LookingDownX() );
		}
		finally
		{
			RenderHost.Current.Shadows.MaxShadows = max;
		}

		Assert.IsTrue( spot.ShadowReport.Read().Resolution > 0, "the spot fills the screen" );
		Assert.AreEqual( ShadowDenial.Budget, point.ShadowReport.Read().Denied );

		lighting.SunShadows = false;
		CollectPrepareSubmit( system, world, LookingDownX() );
		Assert.AreEqual( ShadowDenial.Off, lighting.SunShadowReport.Read().Denied );
	}

	/// <summary>
	/// Reports are published when a frame is submitted: one whose frame is abandoned leaves the last submitted report, and
	/// one not yet submitted publishes nothing.
	/// </summary>
	[TestMethod]
	public void AnAbandonedFrameLeavesTheLastSubmittedReport()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var point = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50 };
		world.Add( point );
		using var system = new RenderSystem();

		CollectAndPrepare( system, world, LookingDownX() );
		Assert.AreEqual( 0UL, point.ShadowReport.Read().Frame, "nothing published before its frame is submitted" );
		system.ShadowMaps.Submitted();
		Assert.AreEqual( 0UL, point.ShadowReport.Read().Frame, "nor once only its shadow maps are" );
		system.ShadowMaps.PublishReports();
		var drawn = point.ShadowReport.Read();
		Assert.IsTrue( drawn.Resolution > 0 );

		point.CastShadows = false;
		CollectAndPrepare( system, world, LookingDownX() );
		system.ShadowMaps.Abandon();
		Assert.AreEqual( drawn, point.ShadowReport.Read(), "the abandoned frame's report never shows" );

		CollectPrepareSubmit( system, world, LookingDownX() );
		Assert.AreEqual( ShadowDenial.Off, point.ShadowReport.Read().Denied, "the next submitted one does" );

		// A child view takes the frame's shadow maps before the frame records the rest (RenderSystem.SubmitShadowsFor); then
		// the frame fails: its reports never show
		var published = point.ShadowReport.Read();
		point.CastShadows = true;
		CollectAndPrepare( system, world, LookingDownX() );
		system.ShadowMaps.Submitted();
		system.ShadowMaps.Abandon();
		Assert.AreEqual( published, point.ShadowReport.Read(), "the failed frame's report never shows" );
	}

	/// <summary>
	/// A sun role taken by another light gets a fresh report: a view noted before the change, published after it, writes into
	/// the old one, and the new owner's stays empty.
	/// </summary>
	[TestMethod]
	public void ARoleTakenOverGetsAFreshReport()
	{
		var world = new RenderWorld();
		using var system = new RenderSystem();
		var old = world.Lighting.SunShadowReport;

		CollectAndPrepare( system, world, LookingDownX() );
		world.Lighting.SunShadowReport = new ShadowReportSlot();
		system.ShadowMaps.Submitted();
		system.ShadowMaps.PublishReports();
		Assert.IsTrue( old.Read().Resolution > 0, "the old owner's view wrote into its report" );
		Assert.AreEqual( 0UL, world.Lighting.SunShadowReport.Read().Frame, "the new owner's is untouched" );
	}

	/// <summary>
	/// A sun or extra sun whose color is black lights nothing and says so, rather than keeping another light's report.
	/// </summary>
	[TestMethod]
	public void BlackSunsSayTheyLightNothing()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		world.Lighting.ExtraSuns.Add( new ExtraSun { Direction = new Vector3( 0, 0, -1 ), Color = Color.Black, Shadows = true } );
		using var system = new RenderSystem();
		CollectPrepareSubmit( system, world, LookingDownX() );
		Assert.AreEqual( ShadowDenial.NoLight, world.Lighting.SunShadowReport.Read().Denied );
		Assert.AreEqual( ShadowDenial.NoLight, world.Lighting.ExtraSunShadowReports[0].Read().Denied );
	}

	/// <summary>
	/// A visible light past the most a view packs (<see cref="Borealis.Features.LightBinnerFeature.MaxLights"/>) says why it
	/// has no shadow, rather than "not in view".
	/// </summary>
	[TestMethod]
	public void LightsPastThePackingLimitSaySo()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var lights = new List<LightObject>();
		for ( int i = 0; i < Borealis.Features.LightBinnerFeature.MaxLights + 2; i++ )
		{
			lights.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 200 + i % 50 * 4, (i / 50 - 20) * 4, 0 ) ) ) { Radius = 3 } );
			world.Add( lights[^1] );
		}

		using var system = new RenderSystem();
		CollectPrepareSubmit( system, world, LookingDownX() );
		var past = lights.Count( l => l.ShadowReport.Read().Denied == ShadowDenial.TooManyLights );
		Assert.AreEqual( 4, past, "two slots are kept back: the last four visible lights aren't packed" );
		Assert.IsTrue( lights.All( l => l.ShadowReport.Read().Frame != 0 ), "every visible light says something" );

		// Lights without shadows past the limit say so too: they light nothing, which "shadows off" wouldn't explain
		foreach ( var light in lights ) light.CastShadows = false;
		CollectPrepareSubmit( system, world, LookingDownX() );
		Assert.AreEqual( 4, lights.Count( l => l.ShadowReport.Read().Denied == ShadowDenial.TooManyLights ) );
		Assert.AreEqual( lights.Count - 4, lights.Count( l => l.ShadowReport.Read().Denied == ShadowDenial.Off ), "the packed ones' shadows are off" );
	}

	/// <summary>
	/// Within a frame a light's best view says: one view's map isn't undone by a smaller one, or by none, from another.
	/// </summary>
	[TestMethod]
	public void ABetterViewInTheSameFrameWins()
	{
		var report = new ShadowReport();
		report.Note( 5, 512, 1, ShadowDenial.None );
		report.Note( 5, 0, 0, ShadowDenial.TooSmall );
		report.Note( 5, 256, 1, ShadowDenial.None );
		Assert.AreEqual( 512, report.Resolution );

		report.Note( 5, 1024, 1, ShadowDenial.None );
		Assert.AreEqual( 1024, report.Resolution );

		report.Note( 6, 0, 0, ShadowDenial.Budget );
		Assert.AreEqual( (0, ShadowDenial.Budget), (report.Resolution, report.Denied), "a new frame starts over" );
	}
}
