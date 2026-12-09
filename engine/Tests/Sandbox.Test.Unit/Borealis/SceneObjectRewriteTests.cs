using Sandbox.Rendering;
using Sandbox.Rendering.Bridge;

namespace BorealisTests;

/// <summary>
/// Changes that reach a scene object's render object: a cubemap switched off and on again
/// (<see cref="SceneObject.RenderingEnabled"/>), and a dynamic object's material, which its stencil need follows.
/// </summary>
[TestClass, DoNotParallelize]
public class SceneObjectRewriteTests
{
	bool deferred, overlapping;

	[TestInitialize]
	public void Begin()
	{
		ThreadSafe.MarkMainThread();
		WorldLightingSyncTests.WithoutNativeWind();
		deferred = RenderSync.DeferWrites;
		overlapping = RenderSync.Overlapping;
		RenderSync.DeferWrites = false;
		RenderSync.Overlapping = false;
	}

	[TestCleanup]
	public void End()
	{
		RenderSync.DeferWrites = deferred;
		RenderSync.Overlapping = overlapping;
	}

	/// <summary>
	/// A cubemap's <see cref="SceneObject.RenderingEnabled"/> reaches its probe both ways, written as it's made and at the
	/// sync point, and one made switched off starts hidden.
	/// </summary>
	[TestMethod]
	public void CubemapsSwitchTheirProbesOffAndOn()
	{
		var world = new SceneWorld();
		var render = new WorldRender( world );
		try
		{
			var cube = new SceneCubemap( world );
			var off = new SceneCubemap( world ) { RenderingEnabled = false };
			render.Prepare();
			var probe = (Borealis.EnvMapObject)render.Find( cube );
			Assert.IsNotNull( probe, "the cubemap's probe" );
			Assert.IsTrue( probe.Visible, "on by default" );
			Assert.IsFalse( ((Borealis.EnvMapObject)render.Find( off )).Visible, "made switched off" );

			cube.RenderingEnabled = false;
			Assert.IsFalse( probe.Visible, "switched off" );
			cube.RenderingEnabled = true;
			Assert.IsTrue( probe.Visible, "and on again" );

			RenderSync.DeferWrites = true;
			cube.RenderingEnabled = false;
			Assert.IsTrue( probe.Visible, "waits for the sync point" );
			RenderSync.Run();
			Assert.IsFalse( probe.Visible, "switched off at the sync point" );
			cube.RenderingEnabled = true;
			RenderSync.Run();
			Assert.IsTrue( probe.Visible, "and on again at the next" );
		}
		finally
		{
			render.Dispose();
			world.Delete();
		}
	}

	/// <summary>
	/// Each material change of a dynamic object writes its render object again, so whether its view's depth needs a stencil
	/// follows the material (off, on, off, the vertices kept); setting the material it has writes nothing.
	/// </summary>
	[TestMethod]
	public void ADynamicObjectsMaterialChangeWritesItAgain()
	{
		var world = new SceneWorld();
		var render = new WorldRender( world );

		// Stand-ins: compared by reference only, as no native material system is here
		var plain = (Material)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject( typeof( Material ) );
		var stencilled = (Material)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject( typeof( Material ) );
		System.GC.SuppressFinalize( plain );
		System.GC.SuppressFinalize( stencilled );
		try
		{
			var dynamic = new SceneDynamicObject( world );
			dynamic.Init( Graphics.PrimitiveType.Triangles );
			dynamic.AddVertex( new Vertex( Vector3.Zero ) );
			render.Prepare();
			Assert.AreEqual( 0, render.PendingChanges );

			RenderSync.DeferWrites = true;
			foreach ( var (material, what) in new[] { (plain, "a material with no stencil"), (stencilled, "one with a stencil"), (plain, "and back") } )
			{
				dynamic.Material = material;
				Assert.AreEqual( 1, render.PendingChanges, what );
				render.Prepare();
				Assert.AreEqual( 0, render.PendingChanges, $"{what}: written" );
				Assert.AreSame( material, dynamic.ManagedMaterial );
			}

			dynamic.Material = plain;
			Assert.AreEqual( 0, render.PendingChanges, "the material it has writes nothing" );
			Assert.AreEqual( 1, dynamic.ManagedVertices.Count, "the vertices are kept" );
		}
		finally
		{
			render.Dispose();
			world.Delete();
		}
	}

	/// <summary>A material that needs a light probe the engine's flags don't ask for, as a legacy shader's does.</summary>
	sealed class LegacyProbeMaterial : Borealis.GpuMaterial
	{
		public override string Name => "legacy prop";
		public override bool IsTranslucent => false;
		public override bool IsAlphaTest => false;
		public override bool ReadsFrameBuffer => false;
		public override bool ShadowFastPath => false;
		public override bool NeedsLightProbe => true;
		internal override bool NeedsUnflaggedLightProbe => true;
		public override ulong SimilarityKey => 0;
		public override void Dispose() { }
	}

	/// <summary>
	/// A mesh whose legacy draw needs a light probe asks for one by itself; once code turns the object's
	/// <c>NeedsLightProbe</c> off (it was off already, the materials having set nothing), the mesh is written again and asks
	/// for none, and code turning it on again is kept too.
	/// </summary>
	[TestMethod]
	public void CodeTurningTheLightProbeOffIsKept()
	{
		var world = new SceneWorld();
		var render = new WorldRender( world );
		using var material = new LegacyProbeMaterial();
		try
		{
			var obj = new SceneCustomObject( world );
			var mesh = new Borealis.MeshObject( new Borealis.RenderMesh( new BBox( new Vector3( -1 ), new Vector3( 1 ) ), [[new Borealis.RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material )]] ), Transform.Zero );
			render.Prepare();
			Assert.IsFalse( obj.Flags.NeedsLightProbe, "its materials set nothing" );
			WorldRender.ApplyMeshLayers( obj, mesh );
			Assert.IsTrue( mesh.NeedsLightProbe, "the legacy draw asks for a probe" );

			RenderSync.DeferWrites = true;
			obj.Flags.NeedsLightProbe = false;
			Assert.AreEqual( 1, render.PendingChanges, "turning it off where it was off still writes the object" );
			render.Prepare();
			WorldRender.ApplyMeshLayers( obj, mesh );
			Assert.IsFalse( mesh.NeedsLightProbe, "code turned it off" );

			obj.Flags.NeedsLightProbe = true;
			WorldRender.ApplyMeshLayers( obj, mesh );
			Assert.IsTrue( mesh.NeedsLightProbe, "and on again" );
		}
		finally
		{
			render.Dispose();
			world.Delete();
		}
	}
}
