using System.Collections.Generic;
using System.Linq;

namespace SceneTests.Core;

/// <summary>
/// Component itself isn't a key in the scene's object index, so the lookups have to handle
/// it specially. These pin that querying by Component finds every enabled component.
/// </summary>
[TestClass]
public class GetAllComponentsTest
{
	[TestMethod]
	public void GetAllComponentsReturnsEveryType()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var a = scene.CreateObject().Components.Create<ModelRenderer>();
		var b = scene.CreateObject().Components.Create<CameraComponent>();
		var c = scene.CreateObject().Components.Create<PointLight>();

		var all = scene.GetAllComponents<Component>().ToList();
		CollectionAssert.IsSubsetOf( new Component[] { a, b, c }, all );
		Assert.AreEqual( all.Count, all.Distinct().Count() );

		Assert.AreEqual( all.Count, scene.GetAll<Component>().Count() );
		Assert.IsNotNull( scene.Get<Component>() );

		var list = new List<Component>();
		scene.GetAll( list );
		CollectionAssert.AreEquivalent( all, list );

		CollectionAssert.AreEquivalent( all, scene.GetAllComponents( typeof( Component ) ).ToList() );
	}

	[TestMethod]
	public void GetAllComponentsSkipsDisabled()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var enabled = scene.CreateObject().Components.Create<ModelRenderer>();
		var disabled = scene.CreateObject().Components.Create<PointLight>();
		disabled.Enabled = false;

		var all = scene.GetAllComponents<Component>().ToList();
		CollectionAssert.Contains( all, enabled );
		CollectionAssert.DoesNotContain( all, disabled );
		CollectionAssert.DoesNotContain( scene.GetAllComponents( typeof( Component ) ).ToList(), disabled );
	}

	[TestMethod]
	public void GetAllComponentsSkipsDestroyed()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var kept = scene.CreateObject().Components.Create<ModelRenderer>();
		var destroyed = scene.CreateObject().Components.Create<CameraComponent>();
		destroyed.Destroy();

		var all = scene.GetAllComponents<Component>().ToList();
		CollectionAssert.Contains( all, kept );
		CollectionAssert.DoesNotContain( all, destroyed );
		CollectionAssert.DoesNotContain( scene.GetAllComponents( typeof( Component ) ).ToList(), destroyed );
	}

	[TestMethod]
	public void GetAllComponentsToleratesChangesWhileEnumerating()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		for ( int i = 0; i < 4; i++ )
			scene.CreateObject().Components.Create<ModelRenderer>();

		int seen = 0;
		foreach ( var component in scene.GetAllComponents<Component>() )
		{
			seen++;
			scene.CreateObject().Components.Create<PointLight>();
			component.Destroy();
		}

		Assert.IsTrue( seen >= 4 );
		Assert.AreEqual( seen, scene.GetAllComponents<Component>().Count() );
	}

	[TestMethod]
	public void GetAllGameObjectSystems()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var systems = scene.GetAll<GameObjectSystem>().ToList();
		Assert.IsTrue( systems.Count > 0 );
		Assert.IsNotNull( scene.Get<GameObjectSystem>() );
	}
}
