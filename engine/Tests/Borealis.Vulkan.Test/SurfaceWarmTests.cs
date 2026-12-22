using Borealis.Backend;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// <see cref="SurfaceShaders.Warm"/> reads the default surfaces' modules ahead (their [Material] structs reflected with Slang),
/// so the first material converted to one doesn't wait for it on the thread that asks, the main thread for a model first
/// drawn after a load (skin's took 0.4 s there).
/// </summary>
[TestClass]
[DoNotParallelize]
public class SurfaceWarmTests : GpuTest
{
	[TestMethod]
	public void WarmReadsTheDefaultSurfacesModules()
	{
		using var backend = new BackendDevice( Device );
		var core = backend.Content.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "skin.shader" ) ) ) ?? throw Missing.ContentError( "No core shaders" );
		var skin = Path.GetFullPath( Path.Combine( core, "shaders", "skin.shader" ) );
		backend.Surfaces.ConvertShaders = true;
		backend.Surfaces.CompileInBackground = true;
		backend.Surfaces.Warm();

		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( !ConvertedMaterial.HasModule( skin ) && clock.Elapsed.TotalSeconds < 120 ) System.Threading.Thread.Sleep( 50 );
		Assert.IsTrue( ConvertedMaterial.HasModule( skin ), "skin.shader's module wasn't read ahead" );
		backend.Surfaces.WarmingModules?.Wait( TimeSpan.FromSeconds( 120 ) );
		Assert.IsTrue( backend.Surfaces.WaitForCompiles( TimeSpan.FromSeconds( 120 ) ) );

		using var preview = (SurfaceMaterial)backend.Surfaces.CreateMaterial( skin, null, null );
		using var game = (SurfaceMaterial)backend.Surfaces.CreateMaterial( Path.Combine( core, "shaders", "glass.shader" ), null, null );
		var visible = backend.Surfaces.For( preview );
		var original = backend.Surfaces.For( game );
		Assert.IsNotNull( visible );
		Assert.IsNotNull( original );
		backend.Surfaces.MarkWarmedPrograms();
		Assert.AreSame( visible, backend.Surfaces.For( preview ) );
		backend.Surfaces.ReleaseUnusedPrograms();
		Assert.IsTrue( backend.Surfaces.Retired > 0 );
		for ( int i = 0; i <= SurfaceShaders.RetireFrames; i++ ) backend.Surfaces.BeginFrame();
		backend.Surfaces.WaitForReleased();
		Assert.AreEqual( 0, backend.Surfaces.Retired );
		Assert.IsTrue( original.Released );
		Assert.IsFalse( visible.Released );
		Assert.AreSame( visible, backend.Surfaces.For( preview ) );

		backend.Surfaces.Warm();
		Assert.IsTrue( backend.Surfaces.WaitForCompiles( TimeSpan.FromSeconds( 120 ) ) );
		var rejoined = backend.Surfaces.For( game );
		Assert.IsNotNull( rejoined );
		Assert.AreNotSame( original, rejoined );
		backend.Surfaces.WarmingModules.Wait( TimeSpan.FromSeconds( 120 ) );
	}
}
