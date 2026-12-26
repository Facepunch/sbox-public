using Borealis;
using Borealis.Gpu;
using BorealisTests.Headless;
using System.Linq;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// Whether one view's draws are recorded into several lists (<see cref="GpuDevice.SplitsViews"/>).
/// </summary>
[TestClass]
[DoNotParallelize]
public class ViewSplitTests
{
	static HeadlessDevice Device => HeadlessRenderHost.Headless;

	static int OpaqueLists()
	{
		var world = new RenderWorld();
		using var material = new HeadlessMaterial( "stone", "complex" );
		for ( int i = 0; i < 400; i++ )
			world.Add( new MeshObject( new RenderMesh( new HeadlessMesh( $"stone {i}" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material )]] ), new Transform( new Vector3( 20 + i, (i % 9) - 4, 0 ) ) ) );

		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem { ParallelRecording = true };

		using var frame = Device.Capture();
		RenderHost.Current.NextFrame();
		system.Render( world, LookingDownX(), target );
		return frame.Commands.Count( c => c.Op == GpuOp.Bind && c.Scope.Contains( "Opaque Forward" ) );
	}

	[TestMethod]
	public void ViewIsSplitAcrossRecordWorkers()
	{
		if ( System.Environment.ProcessorCount <= 2 ) Assert.Inconclusive( "needs record workers" );
		Assert.IsTrue( OpaqueLists() > 1 );
	}

	/// <summary>Each list would load and store the whole targets again.</summary>
	[TestMethod]
	public void ViewStaysInOneListWhereSplitsCostMore()
	{
		Device.SplitViews = false;
		try
		{
			Assert.AreEqual( 1, OpaqueLists() );
		}
		finally
		{
			Device.SplitViews = true;
		}
	}
}
