using Sandbox.Engine;
using System;
using System.Threading;

namespace MountingTests;

[TestClass]
public class MountedGameResourceTest
{
	const string Path = "mount://testgame/resources/test.custom";

	[TestInitialize]
	public async Task MountSource()
	{
		Sandbox.Mounting.Directory.AddAssembly( GetType().Assembly );
		var mount = await Sandbox.Mounting.Directory.Mount( "testgame" );
		Assert.IsNotNull( mount );
		Assert.IsNull( ResourceLibrary.Get<TestGameCustomResource>( Path ) );
	}

	[TestCleanup]
	public void UnmountSource()
	{
		Sandbox.Mounting.Directory.RemoveAssembly( GetType().Assembly );
	}

	[TestMethod]
	public void CustomResourceLoadsThroughJsonReference()
	{
		using var context = new MountedResourceTestContext();
		var resource = Json.Deserialize<TestGameCustomResource>( $"\"{Path}\"" );
		Assert.IsNotNull( resource );
		Assert.AreEqual( 42, resource.Value );
		Assert.IsTrue( resource.IsInitialized );
		Assert.AreSame( resource, ResourceLibrary.Get<TestGameCustomResource>( Path ) );
		Assert.IsFalse( resource.IsPromise );
	}

	[TestMethod]
	public void GenericCategoryPreservesAssetExtension()
	{
		using var context = new MountedResourceTestContext();
		var loader = Sandbox.Mounting.Directory.Get( "testgame" ).GetByPath( Path );
		Assert.IsNotNull( loader );
		Assert.AreEqual( Sandbox.Mounting.ResourceType.GameResource, loader.Type );
		Assert.AreEqual( "resources/test.custom", loader.RelativePath );
	}

	/// <summary>
	/// Game scripts can mount an installed game, list it and inspect its registered resources.
	/// </summary>
	[TestMethod]
	public async Task ScriptReadsMountedResource()
	{
		using var packages = new PackageLoader( "MountScriptTest", GetType().Assembly );
		using var context = new MountedResourceTestContext();
		GlobalContext.Current.ReplaceScriptAssembly = packages.ReplaceScriptAssembly;

		await Sandbox.Mounting.Directory.SetMountState( "testgame", false );
		var script = GlobalContext.Current.Scripting;
		var result = script.LoadFile( "mount.csx", $$"""
			using Sandbox.Mounting;

			async Task<string> ReadMountedPath()
			{
				var mount = await Sandbox.Mounting.Directory.Mount( "testgame" );
				var loader = mount.GetByPath( "{{Path}}" );
				foreach ( var info in Directory.GetAll() )
				{
					if ( info.Ident == mount.Ident && info.Mounted && loader.Type == ResourceType.GameResource )
					{
						return loader.Path;
					}
				}

				return null;
			}
			""" );

		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		// Worker-based mounting yields; headless tests must pump both engine and script continuations.
		var reading = script.Run<Task<string>>( "return ReadMountedPath();" );
		Assert.IsTrue( SpinWait.SpinUntil( () =>
		{
			EngineLoop.RunAsyncTasks();
			script.Tick();
			return reading.IsCompleted;
		}, TimeSpan.FromSeconds( 10 ) ), "The mount script did not complete while pumping continuations." );
		Assert.AreEqual( Path, await reading );
	}

	[TestMethod]
	public void UnmountReleasesRegisteredResource()
	{
		using var context = new MountedResourceTestContext();
		var resource = GameResource.Load<TestGameCustomResource>( Path );
		Assert.IsNotNull( resource );

		Sandbox.Mounting.Directory.RemoveAssembly( GetType().Assembly );

		Assert.IsFalse( resource.IsValid );
		Assert.IsNull( ResourceLibrary.Get<TestGameCustomResource>( Path ) );
	}

	[TestMethod]
	public void CustomResourceLoadsThroughTypedLoader()
	{
		using var context = new MountedResourceTestContext();
		var resource = GameResource.Load<TestGameCustomResource>( Path );
		Assert.IsNotNull( resource );
		Assert.AreEqual( 42, resource.Value );
		Assert.AreSame( resource, ResourceLibrary.Get<TestGameCustomResource>( Path ) );
	}

	[TestMethod]
	[DataRow( null )]
	[DataRow( "" )]
	[DataRow( "   " )]
	public void TypedLoaderRejectsEmptyPaths( string path )
	{
		using var context = new MountedResourceTestContext();
		Assert.IsNull( GameResource.Load<TestGameCustomResource>( path ) );
	}

	[TestMethod]
	public async Task CustomResourceLoadsThroughAsyncLibrary()
	{
		using var context = new MountedResourceTestContext();
		var resource = await ResourceLibrary.LoadAsync<TestGameCustomResource>( Path );
		Assert.IsNotNull( resource );
		Assert.AreEqual( 42, resource.Value );
		Assert.AreSame( resource, ResourceLibrary.Get<TestGameCustomResource>( Path ) );
	}

	[DataTestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public async Task GameResourceLoadingPreservesMountedSceneCategory( bool asynchronous )
	{
		using var context = new MountedResourceTestContext();
		const string scenePath = "mount://testgame/maps/testlevel.scene";
		var resource = asynchronous
			? await ResourceLibrary.LoadAsync<SceneFile>( scenePath )
			: GameResource.Load<SceneFile>( scenePath );

		Assert.IsNotNull( resource );
		Assert.AreSame( resource, SceneFile.Load( scenePath ) );
	}

	[TestMethod]
	public async Task MountedGameResourceLoadingRejectsWorkerThreads()
	{
		using var context = new MountedResourceTestContext();
		var exception = await Assert.ThrowsExceptionAsync<System.Exception>( async () =>
			await Task.Run( () => Sandbox.Mounting.Directory.TryLoadAsync( Path ) ) );

		Assert.AreEqual( "LoadResource must be called on the main thread!", exception.Message );
		Assert.IsNull( ResourceLibrary.Get<TestGameCustomResource>( Path ) );
	}

	[TestMethod]
	public async Task ConcurrentMountedLoadsShareRegistrationAndLifetime()
	{
		using var context = new MountedResourceTestContext();
		const string pendingPath = "mount://testgame/resources/pending.custom";
		var loader = Sandbox.Mounting.Directory.Get( "testgame" ).GetByPath( pendingPath ) as TestGamePendingResource;
		Assert.IsNotNull( loader );
		var first = ResourceLibrary.LoadAsync<TestGameCustomResource>( pendingPath );
		var second = ResourceLibrary.LoadAsync<TestGameCustomResource>( pendingPath );
		Assert.IsFalse( first.IsCompleted );
		Assert.IsFalse( second.IsCompleted );

		var resource = new TestGameCustomResource();
		loader.Completion.SetResult( resource );
		Assert.AreSame( resource, await first );
		Assert.AreSame( resource, await second );
		Assert.IsTrue( resource.IsInitialized );
		Assert.AreSame( resource, ResourceLibrary.Get<TestGameCustomResource>( pendingPath ) );

		Sandbox.Mounting.Directory.RemoveAssembly( GetType().Assembly );
		Assert.IsFalse( resource.IsValid );
		Assert.IsNull( ResourceLibrary.Get<TestGameCustomResource>( pendingPath ) );
	}

	[TestMethod]
	public async Task MountedResourceLoadsThroughBaseResourceType()
	{
		using var context = new MountedResourceTestContext();
		var resource = await ResourceLibrary.LoadAsync<GameResource>( Path );
		Assert.IsInstanceOfType<TestGameCustomResource>( resource );
		Assert.AreSame( resource, Json.Deserialize<GameResource>( $"\"{Path}\"" ) );
	}

	[TestMethod]
	public void ContextResetReleasesResourcesAndAllowsReload()
	{
		using var context = new MountedResourceTestContext();
		var first = GameResource.Load<TestGameCustomResource>( Path );
		Assert.IsNotNull( first );
		GlobalContext.Current.Reset();

		Assert.IsFalse( first.IsValid );
		Assert.IsNull( ResourceLibrary.Get<TestGameCustomResource>( Path ) );

		var second = GameResource.Load<TestGameCustomResource>( Path );
		Assert.IsNotNull( second );
		Assert.AreNotSame( first, second );
		Assert.IsTrue( second.IsInitialized );
	}

	[TestMethod]
	public void MountedResourceIsCachedPerContext()
	{
		using var context = new MountedResourceTestContext();
		var first = GameResource.Load<TestGameCustomResource>( Path );
		Assert.IsNotNull( first );

		TestGameCustomResource second;
		using ( new MountedResourceTestContext() )
		{
			second = GameResource.Load<TestGameCustomResource>( Path );
			Assert.IsNotNull( second );
			Assert.AreNotSame( first, second );
			Assert.AreSame( second, GameResource.Load<TestGameCustomResource>( Path ) );
			Assert.IsTrue( second.IsInitialized );
		}

		Assert.IsFalse( second.IsValid );
		Assert.IsTrue( first.IsValid );
		Assert.AreSame( first, GameResource.Load<TestGameCustomResource>( Path ) );
	}

	[TestMethod]
	public void UnmountReleasesResourcesFromEachContext()
	{
		using var context = new MountedResourceTestContext();
		var first = GameResource.Load<TestGameCustomResource>( Path );
		Assert.IsNotNull( first );

		using ( new MountedResourceTestContext() )
		{
			var second = GameResource.Load<TestGameCustomResource>( Path );
			Assert.IsNotNull( second );

			Sandbox.Mounting.Directory.RemoveAssembly( GetType().Assembly );

			Assert.IsFalse( first.IsValid );
			Assert.IsFalse( second.IsValid );
			Assert.IsNull( ResourceLibrary.Get<TestGameCustomResource>( Path ) );
		}

		Assert.IsNull( ResourceLibrary.Get<TestGameCustomResource>( Path ) );
	}

	[TestMethod]
	public async Task UnmountDuringLoadDoesNotRegisterResource()
	{
		using var context = new MountedResourceTestContext();
		const string pendingPath = "mount://testgame/resources/pending.custom";
		var loader = Sandbox.Mounting.Directory.Get( "testgame" ).GetByPath( pendingPath ) as TestGamePendingResource;
		Assert.IsNotNull( loader );
		var loading = ResourceLibrary.LoadAsync<TestGameCustomResource>( pendingPath );
		Assert.IsFalse( loading.IsCompleted );

		Sandbox.Mounting.Directory.RemoveAssembly( GetType().Assembly );
		var resource = new TestGameCustomResource();
		loader.Completion.SetResult( resource );

		Assert.IsNull( await loading );
		Assert.IsFalse( resource.IsValid );
		Assert.IsFalse( resource.IsInitialized );
		Assert.IsNull( ResourceLibrary.Get<TestGameCustomResource>( pendingPath ) );
	}

	[TestMethod]
	public void MountedResourceDoesNotCreateMismatchedPromise()
	{
		using var context = new MountedResourceTestContext();
		Assert.IsNull( GameResource.Load<Surface>( Path ) );
		Assert.IsInstanceOfType<TestGameCustomResource>( ResourceLibrary.Get<GameResource>( Path ) );
	}

	[TestMethod]
	public async Task AsyncLibraryRejectsMismatchedResourceType()
	{
		using var context = new MountedResourceTestContext();
		Assert.IsNull( await ResourceLibrary.LoadAsync<Surface>( Path ) );
		Assert.IsInstanceOfType<TestGameCustomResource>( ResourceLibrary.Get<GameResource>( Path ) );
	}

	/// <summary>Saving a reference to a mounted texture saves its mount path, and loads it again from there.</summary>
	[TestMethod]
	public void MountedTexturesSaveTheirMountPath()
	{
		const string path = "mount://testgame/gfx/sprites/mario.png.vtex";
		var texture = Texture.Load( path );
		Assert.IsNull( texture.FilePath(), "there's no compiled file to look for" );

		var json = Json.Serialize( new Sprite.Frame { Texture = texture } );
		StringAssert.Contains( json, path );
		texture.Dispose();

		var frame = Json.Deserialize<Sprite.Frame>( json );
		Assert.AreEqual( path, frame.Texture?.ResourcePath );
		Assert.AreSame( Texture.Load( path ), frame.Texture );
	}

	/// <summary>A texture several entries return is one texture with the first path, and a built-in one is never renamed.</summary>
	[TestMethod]
	public void SharedMountedTexturesKeepOneIdentity()
	{
		using var shared = Texture.Create( 1, 1 ).Finish();
		var context = new Sandbox.Mounting.MountContext( Sandbox.Mounting.Directory.Get( "testgame" ) );
		context.Add( Sandbox.Mounting.ResourceType.Texture, "one", new TextureLoader( shared ) );
		context.Add( Sandbox.Mounting.ResourceType.Texture, "two", new TextureLoader( shared ) );
		context.Add( Sandbox.Mounting.ResourceType.Texture, "missing", new TextureLoader( Texture.Black ) );

		Assert.AreSame( shared, Texture.Load( "mount://testgame/one.vtex" ) );
		Assert.AreSame( shared, Texture.Load( "mount://testgame/two.vtex" ) );
		Assert.AreEqual( "mount://testgame/one.vtex", shared.ResourcePath );

		Assert.AreSame( Texture.Black, Texture.Load( "mount://testgame/missing.vtex" ) );
		Assert.IsTrue( string.IsNullOrEmpty( Texture.Black.ResourcePath ) );
	}

	sealed class TextureLoader( Texture texture ) : Sandbox.Mounting.ResourceLoader
	{
		protected override object Load() => texture;
	}
}
