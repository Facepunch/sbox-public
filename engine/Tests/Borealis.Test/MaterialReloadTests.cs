using Borealis;
using Borealis.Features;
using BorealisTests.Headless;
using System.Linq;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// A material that changes in place (its file reloaded, features set in code) moves the meshes drawing it to the passes it
/// now belongs in: a mesh holds its draws' blend, alpha test and depth fast path, and works out its blend from them once.
/// </summary>
// Frames go through Borealis's ShadowMapper, whose cache and frame counter are static
[TestClass]
[DoNotParallelize]
public class MaterialReloadTests
{
	static RenderMesh MeshOf( GpuMaterial material, bool callFastPath = true )
		=> new( new HeadlessMesh( "box" ), UnitBox, [[RenderMesh.Classified( new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material, CallFastPath: callFastPath ) )]] );

	static (int Opaque, int Translucent) Passes( RenderSystem system, RenderWorld world )
	{
		CollectAndPrepare( system, world, LookingDownX() );
		var runs = system.GetFeature<MeshRenderFeature>().RunsFor( system.MainPass );
		return (runs.Opaque.Sum( r => r.Count ), runs.Translucent.Sum( r => r.Count ));
	}

	[TestMethod]
	public void OpaqueMaterialReloadedAsGlassMovesItsMeshToTheTranslucentPass()
	{
		using var material = new HeadlessMaterial( "window", "complex" ) { FastPath = true };
		var mesh = MeshOf( material );
		var obj = new MeshObject( mesh, new Transform( new Vector3( 100, 0, 0 ) ) );
		var world = new RenderWorld();
		world.Add( obj );

		using var system = new RenderSystem();
		Borealis.Shadows.ShadowMapper.ResetCache();
		Assert.AreEqual( (1, 0), Passes( system, world ), "opaque before the reload" );
		Assert.IsTrue( mesh.Draws[0].ShadowFastPath );

		// Its file reloaded as glass
		material.Translucent = true;
		material.Restamp();
		Assert.IsTrue( mesh.MaterialsChanged, "the mesh was made from what the material was" );

		// What the scene does at its sync: the objects drawing it take the mesh classified again
		var reclassified = mesh.Reclassified();
		Assert.AreNotSame( mesh, reclassified );
		Assert.IsFalse( reclassified.MaterialsChanged );
		Assert.AreEqual( MeshBlend.Translucent, reclassified.BlendForLod( 0 ) );
		Assert.IsTrue( reclassified.Draws[0].Translucent );
		Assert.IsFalse( reclassified.Draws[0].ShadowFastPath, "a blended draw's depth isn't the fast path's" );
		Assert.AreSame( mesh.Geometry, reclassified.Geometry, "the same buffers" );

		obj.Mesh = reclassified;
		Assert.AreEqual( (0, 1), Passes( system, world ), "translucent after it" );
	}

	[TestMethod]
	public void AlphaTestedMaterialReloadedAsOpaqueTakesTheFastPathAgain()
	{
		using var material = new HeadlessMaterial( "fence", "complex" ) { AlphaTest = true, FastPath = true };
		var mesh = MeshOf( material );
		var noFastCall = MeshOf( material, callFastPath: false );
		Assert.IsTrue( mesh.Draws[0].AlphaTest );
		Assert.IsFalse( mesh.Draws[0].ShadowFastPath, "an alpha-tested draw keeps its own depth" );

		var obj = new MeshObject( mesh, new Transform( new Vector3( 100, 0, 0 ) ) );
		var world = new RenderWorld();
		world.Add( obj );
		using var system = new RenderSystem();
		Borealis.Shadows.ShadowMapper.ResetCache();
		Assert.AreEqual( (1, 0), Passes( system, world ) );

		material.AlphaTest = false;
		material.Restamp();

		var reclassified = mesh.Reclassified();
		Assert.IsFalse( reclassified.Draws[0].AlphaTest );
		Assert.IsTrue( reclassified.Draws[0].ShadowFastPath, "its depth takes the fast path now" );
		Assert.IsFalse( noFastCall.Reclassified().Draws[0].ShadowFastPath, "unless its draw call doesn't allow it" );

		obj.Mesh = reclassified;
		Assert.AreEqual( (1, 0), Passes( system, world ), "still opaque" );
	}

	[TestMethod]
	public void MeshesOfUnchangedMaterialsAreKept()
	{
		using var changed = new HeadlessMaterial( "changed", "complex" );
		using var kept = new HeadlessMaterial( "kept", "complex" );
		var before = MeshOf( changed );
		changed.Restamp();

		// Made after the change: up to date
		var after = MeshOf( changed );
		var other = MeshOf( kept );
		Assert.IsTrue( before.MaterialsChanged );
		Assert.IsFalse( after.MaterialsChanged );
		Assert.AreSame( after, after.Reclassified() );
		Assert.AreSame( other, other.Reclassified() );

		// Stamps only move on: a later change of another material doesn't make this one's mesh stale
		kept.Restamp();
		Assert.IsFalse( after.MaterialsChanged );
		Assert.IsTrue( other.MaterialsChanged );
	}
}
