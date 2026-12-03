using System.Reflection;

namespace EngineTests;

/// <summary>
/// A model drawn only directly (Graphics.DrawModel, no world drawing it) across a reload: the draws the backend keeps are
/// made again from the mesh the device makes of the file as it is, not the one made before.
/// </summary>
[TestClass]
public class StreamedModelReloadTests
{
	const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

	[TestMethod]
	public void ADirectlyDrawnModelIsMadeAgainAfterAReload()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var services = borealis.Services;
		var original = services.AsyncModels;
		services.AsyncModels = true;
		try
		{
			var model = Model.Load( "models/dev/box.vmdl" );
			var geometryOf = typeof( BorealisVulkanRenderBackend ).GetMethod( "GeometryOf", Any );
			Borealis.RenderMesh Source()
			{
				for ( int i = 0; i < 200; i++ )
				{
					var geometry = geometryOf.Invoke( borealis, [model, 0] );
					if ( geometry.GetType().GetField( "Source", Any ).GetValue( geometry ) is Borealis.RenderMesh mesh ) return mesh;
					services.BeginFrame();
					System.Threading.Thread.Sleep( 5 );
				}

				return null;
			}

			var before = Source();
			Assert.IsNotNull( before, "drawn from the device's mesh" );
			Assert.AreSame( before, Source(), "kept while nothing changed" );

			// Reloaded: its revision moves, as Resource.OnResourceReloaded moves it
			typeof( Resource ).GetProperty( "Revision", Any ).SetValue( model, model.Revision + 1 );
			var after = Source();
			Assert.IsNotNull( after );
			Assert.AreNotSame( before, after, "made again from the file as it is, not the mesh made before the reload" );
		}
		finally
		{
			services.AsyncModels = original;
		}
	}
}
