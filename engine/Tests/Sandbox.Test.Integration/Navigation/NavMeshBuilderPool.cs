using Sandbox.Navigation;

namespace NavigationTests;

/// <summary>
/// Tile builders own tens of MiB each. Limit their concurrency on load and release them with the navmesh.
/// </summary>
[TestClass]
[DoNotParallelize]
public class NavMeshBuilderPool
{
	[TestMethod]
	public void LoadingDoesNotIncreaseTheTileBudgetOrLimitGameplay()
	{
		Assert.AreEqual( 3, NavMesh.TileBudget( 3, loadingGame: true ) );
		Assert.AreEqual( 8, NavMesh.TileBudget( 31, loadingGame: true ) );
		Assert.AreEqual( 31, NavMesh.TileBudget( 31, loadingGame: false ) );
	}

	[TestMethod]
	public async Task BuildersGoWhenTheNavmeshIsDisposed()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		scene.Floor( Vector3.Zero, 1400 );
		await scene.NavMesh.Generate( scene.PhysicsWorld );
		Assert.IsTrue( NavMesh.PooledBuilders > 0, "The builds left their builders for the next" );

		scene.NavMesh.Dispose();
		Assert.AreEqual( 0, NavMesh.PooledBuilders );
	}

	/// <summary>
	/// A load's builders would otherwise stay live through the collection after its loading screen.
	/// </summary>
	[TestMethod]
	public async Task ALoadsBuildersGoWhenItsScreenGoes()
	{
		var screenBefore = LoadingScreen.IsVisible;
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			LoadingScreen.IsVisible = true;
			scene.Floor( Vector3.Zero, 8000 );
			await scene.NavMesh.Generate( scene.PhysicsWorld );
			if ( NavMesh.PooledBuilders <= NavMesh.IdleBuilders ) Assert.Inconclusive( $"The load ran only {NavMesh.PooledBuilders} builders at once" );

			LoadingScreen.IsVisible = false;
			Assert.AreEqual( NavMesh.IdleBuilders, NavMesh.PooledBuilders, "All but the idle builders went with the screen" );
		}
		finally
		{
			LoadingScreen.IsVisible = screenBefore;
			scene.NavMesh.Dispose();
		}
	}
}
