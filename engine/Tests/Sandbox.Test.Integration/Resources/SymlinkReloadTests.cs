using Sandbox.Engine;
using Sandbox.Resources;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Sandbox.Tasks;

namespace ResourceTests;

/// <summary>
/// Linking files over a resident resource reloads it from the link. Models with a different number of
/// draw calls stand in for different file contents.
/// </summary>
[TestClass]
public class SymlinkReloadTests
{
	string _assetsPath;
	string _folder;
	string _targets;
	readonly List<string> _links = new();

	[TestInitialize]
	public void TestInitialize()
	{
		Project.Clear();

		var project = Project.AddFromFile( "unittest/addons/resources/.sbproj" );
		_assetsPath = project.GetAssetsPath();

		_folder = $"rc_symlink_{Guid.NewGuid():N}";
		_targets = Path.Combine( Path.GetTempPath(), _folder );
		Directory.CreateDirectory( _targets );

		NativeEngine.FullFileSystem.AddProjectPath( "unittest", Project.NativeSearchPath( _assetsPath ) );

		GlobalContext.Current.FileMount = new AggregateFileSystem();
		FileSystem.Mounted.Mount( new LocalFileSystem( _assetsPath ) );

		// Anything a previous test linked and nobody reloaded yet
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
	}

	[TestMethod]
	public void ReloadDetachesActiveAnimationGraphUntilNextUpdate() => CheckGraphReload();

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void ToolsReloadDetachesActiveAnimationGraphUntilNextUpdate()
	{
		ResourceHostMode.RequireToolsMode();
		CheckGraphReload();
	}

	void CheckGraphReload()
	{
		var path = $"{_folder}/human.ag";
		var assets = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "addons/citizen/Assets" );
		var target = Path.Combine( assets, "models/citizen_human/animgraphs/human.ag_c" );
		Link( path + "_c", target );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

		var model = Model.Load( "models/citizen_human/human.vmdl" );
		var graph = Sandbox.Animation.Graph.Load( path );
		var instance = NativeEngine.ModelAnimationInstance.Create();
		try
		{
			instance.SetModel( model.native, Transform.Zero );
			instance.InitAnimation();
			instance.SetAnimGraph2( graph.native );
			instance.SetShouldUseAnimGraph( true );

			void Update()
			{
				instance.Update( .016f );
				instance.CalculateWorldSpaceBones();
				instance.FinishUpdate();
				Assert.IsFalse( instance.GetAnimGraph2Controller().IsNull );
			}

			Update();
			Unlink( path + "_c" );
			Link( path + "_c", target );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			Assert.IsTrue( instance.GetAnimGraph2Controller().IsNull );
			Update();

			foreach ( var dependency in new[] { "animations/clips/idlepose_default.anim_c", "animgraphs/human.skel_c" } )
			{
				var name = $"models/citizen_human/{dependency}";
				var copy = Path.Combine( _targets, Path.GetFileName( name ) );
				File.Copy( Path.Combine( assets, name ), copy );
				Link( name, copy );
				NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
				Assert.IsTrue( instance.GetAnimGraph2Controller().IsNull, name );
				Update();
			}

			Unlink( path + "_c" );
			Link( path + "_c", WriteTarget( "broken.ag_c", 0 ) );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			Assert.IsTrue( instance.GetAnimGraph2Controller().IsNull );
			instance.Update( .016f );
			instance.CalculateWorldSpaceBones();
			instance.FinishUpdate();

			Unlink( path + "_c" );
			Link( path + "_c", target );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			Update();
		}
		finally
		{
			instance.Destroy();
		}
	}

	[TestMethod]
	public unsafe void ReloadResizesOnlyIncompatibleAnimationPoses()
	{
		var path = ResidentModel( "clothing", 1 );
		var model = Model.Load( path );
		var instance = NativeEngine.ModelAnimationInstance.Create();
		try
		{
			instance.SetModel( model.native, Transform.Zero );
			instance.InitAnimation();
			var pose = (AnimationPose*)instance.GetPose();
			Assert.AreEqual( 0, pose->BoneCount );

			var target = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "addons/citizen/Assets/models/citizen_human/human.vmdl_c" );
			Link( path + "_c", target );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			Assert.IsTrue( model.BoneCount > 0 );
			Assert.AreEqual( model.BoneCount, pose->BoneCount );
			instance.SetShouldUseAnimGraph( false );
			instance.SetSequence( "Jump_Standing" );
			instance.Update( .016f );
			instance.CalculateWorldSpaceBones();
			instance.FinishUpdate();

			// A second package can link the same model. Keep its active playback intact.
			var version = pose->Version;
			var cycle = instance.GetSequenceCycle();
			Assert.IsTrue( cycle > 0 );
			Link( path + "_c", target );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			Assert.AreEqual( version, pose->Version );
			Assert.AreEqual( cycle, instance.GetSequenceCycle() );

			Unlink( path + "_c" );
			Unlink( path + "_c" );
			Link( path + "_c", WriteTarget( "static.vmdl_c", 1 ) );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			Assert.AreEqual( 0, pose->BoneCount );
			instance.Update( .016f );
		}
		finally
		{
			instance.Destroy();
		}
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public unsafe void ToolsReloadResizesPosesBeforeModelChanged()
	{
		ResourceHostMode.RequireToolsMode();
		var path = ResidentModel( "pose", 1 );
		var model = Model.Load( path );
		var scene = new Scene();
		var instance = NativeEngine.ModelAnimationInstance.Create();
		try
		{
			instance.SetModel( model.native, Transform.Zero );
			instance.InitAnimation();
			Assert.AreEqual( 0, ((AnimationPose*)instance.GetPose())->BoneCount );

			using var scope = scene.Push();
			var renderer = scene.CreateObject().AddComponent<ModelRenderer>();
			renderer.Model = model;
			var bonesAtReload = -1;
			renderer.ModelChanged += () => bonesAtReload = ((AnimationPose*)instance.GetPose())->BoneCount;

			Link( path + "_c", Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "addons/citizen/Assets/models/citizen_human/human.vmdl_c" ) );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

			Assert.IsTrue( model.BoneCount > 0 );
			Assert.AreEqual( model.BoneCount, bonesAtReload );
		}
		finally
		{
			scene.Destroy();
			instance.Destroy();
		}
	}

	[TestCleanup]
	public void TestCleanup()
	{
		if ( _targets is null ) return;
		foreach ( var link in _links )
			NativeEngine.FullFileSystem.RemoveSymLink( link, "GAME" );

		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		Project.Clear();

		Directory.Delete( _targets, recursive: true );
	}

	[TestMethod]
	[DataRow( true, true, true )]
	[DataRow( true, true, false )]
	[DataRow( true, false, true )]
	[DataRow( false, false, true )]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void PackageScenesKeepSeparatePromises( bool promiseBeforeMount, bool includePath, bool includeGuid )
	{
		ResourceHostMode.RequireToolsMode();
		var guid = Guid.NewGuid();
		var first = $"{_folder}/first.scene";
		var second = $"{_folder}/second.scene";
		var id = new ResourceId { Guid = includeGuid ? guid : null, Path = includePath ? first : null };
		var promise = promiseBeforeMount ? GameResource.GetPromise( typeof( SceneFile ), id ) : null;

		// The mount reads the compiled GUID block. Supply the actual scene data separately.
		Link( first + "_c", MaterialTarget( "white", guid ) );
		Link( second + "_c", MaterialTarget( "default_line", guid ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		Assert.AreEqual( first, NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid ) );

		promise ??= GameResource.GetPromise( typeof( SceneFile ), id );
		Assert.IsNotNull( promise );
		Assert.IsTrue( Game.Resources.TryGetType( "scene", out var type ) );
		var data = File.ReadAllBytes( Path.Combine( _assetsPath, "test.scene_c" ) );
		var compiled = new ResourceSystem.CompiledFile( data, guid, null );
		var other = Game.Resources.LoadGameResourceFromData( type, second + "_c", compiled );
		Assert.IsNotNull( other );
		Assert.AreNotSame( promise, other );
		Assert.AreSame( promise, Game.Resources.LoadGameResourceFromData( type, first + "_c", compiled ) );
		Assert.AreEqual( first, promise.ResourcePath );
		Assert.AreEqual( second, other.ResourcePath );
		Assert.AreEqual( guid, other.Guid );
		Assert.AreSame( other, Game.Resources.Get<SceneFile>( new ResourceId { Guid = guid, Path = second } ) );
		Assert.AreSame( promise, Game.Resources.Get<SceneFile>( guid ) );
		Unlink( first + "_c" );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		Assert.AreSame( other, Game.Resources.Get<SceneFile>( guid ) );
		Unlink( second + "_c" );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		Assert.IsNull( Game.Resources.Get<SceneFile>( guid ) );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void StaleScenePromiseLeavesReusedPathAlone()
	{
		ResourceHostMode.RequireToolsMode();
		var old = $"{_folder}/old.scene";
		var current = $"{_folder}/current.scene";
		var guid = Guid.NewGuid();
		var other = Guid.NewGuid();
		Link( old + "_c", MaterialTarget( "white", other ) );
		Link( current + "_c", MaterialTarget( "default_line", guid ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

		var resident = GameResource.GetPromise( typeof( SceneFile ), new ResourceId { Guid = other, Path = old } );
		var moved = GameResource.GetPromise( typeof( SceneFile ), new ResourceId { Guid = guid, Path = old } );
		Assert.AreSame( resident, Game.Resources.Get<SceneFile>( old ) );
		Assert.AreSame( moved, Game.Resources.Get<SceneFile>( current ) );
		Assert.AreEqual( current, moved.ResourcePath );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void PreMountPromiseSurvivesItsPathBeingReused()
	{
		ResourceHostMode.RequireToolsMode();
		var old = $"{_folder}/old.scene";
		var current = $"{_folder}/current.scene";
		var guid = Guid.NewGuid();
		var other = Guid.NewGuid();
		var promise = GameResource.GetPromise( typeof( SceneFile ), new ResourceId { Guid = guid, Path = old } );

		Link( old + "_c", MaterialTarget( "white", other ) );
		Link( current + "_c", MaterialTarget( "default_line", guid ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

		Assert.IsTrue( Game.Resources.TryGetType( "scene", out var type ) );
		var data = File.ReadAllBytes( Path.Combine( _assetsPath, "test.scene_c" ) );
		var replacement = Game.Resources.LoadGameResourceFromData( type, old + "_c", new( data, other, null ) );
		Assert.IsNotNull( replacement );
		Assert.AreNotSame( promise, replacement );
		Assert.AreSame( promise, Game.Resources.LoadGameResourceFromData( type, current + "_c", new( data, guid, null ) ) );
		Assert.AreSame( replacement, Game.Resources.Get<SceneFile>( old ) );
		Assert.AreSame( promise, Game.Resources.Get<SceneFile>( current ) );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void ShaderFollowsGuidPastCachedReplacement()
	{
		ResourceHostMode.RequireToolsMode();
		var current = _folder + ".shader";
		var old = _folder + "_old.shader";
		var guid = Guid.NewGuid();
		var meta = Path.Combine( _assetsPath, current + ".meta" );
		try
		{
			File.WriteAllText( meta, $$"""{"guid":"{{guid}}"}""" );
			NativeEngine.g_pResourceSystem.NotifyMetaFileChanged( current, true );
			var replacement = Shader.Load( old );
			var moved = Shader.Load( new ResourceId { Guid = guid, Path = old } );
			Assert.AreNotSame( replacement, moved );
			Assert.AreEqual( current, moved.ResourcePath );
		}
		finally
		{
			File.Delete( meta );
			NativeEngine.g_pResourceSystem.NotifyMetaFileChanged( current, false );
		}
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void UnlinkDuringReloadIsProcessedOnNextDrain()
	{
		ResourceHostMode.RequireToolsMode();
		var path = $"{_folder}/reload.vmat";
		var other = $"{_folder}/other.vmat_c";
		var guid = Guid.NewGuid();
		var target = MaterialTarget( "white", guid );
		Link( other, target );
		Link( path + "_c", target );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		var resident = Material.Load( path );
		Unlink( path + "_c" );
		Link( path + "_c", MaterialTarget( "default_line", Guid.NewGuid() ) );

		void OnReload( Material material )
		{
			if ( ReferenceEquals( resident, material ) )
				Unlink( other );
		}

		Material.Reloaded += OnReload;
		try
		{
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		}
		finally
		{
			Material.Reloaded -= OnReload;
		}

		Assert.IsFalse( _links.Contains( other ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		Assert.IsTrue( string.IsNullOrEmpty( NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid ) ) );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void RescanRetiresUnlinkedPackage()
	{
		ResourceHostMode.RequireToolsMode();
		var path = $"{_folder}/removed.vmat";
		var guid = Guid.NewGuid();
		Link( path + "_c", MaterialTarget( "white", guid ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		Assert.AreEqual( path, NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid ) );
		Unlink( path + "_c" );
		NativeEngine.g_pResourceSystem.InvalidateDatabase();
		Assert.IsTrue( string.IsNullOrEmpty( NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid ) ) );
		Assert.IsFalse( NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out _ ) );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void GuidlessLooseFileHidesPackage()
	{
		ResourceHostMode.RequireToolsMode();
		var path = _folder + ".vmat";
		var file = Path.Combine( _assetsPath, path + "_c" );
		var guid = Guid.NewGuid();
		File.Copy( MaterialTarget( "default_line", Guid.Empty ), file );
		try
		{
			Link( path + "_c", MaterialTarget( "white", guid ) );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			Assert.IsFalse( NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out _ ) );
			NativeEngine.g_pResourceSystem.InvalidateDatabase();
			Assert.IsTrue( string.IsNullOrEmpty( NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid ) ) );
		}
		finally
		{
			File.Delete( file );
			NativeEngine.g_pResourceSystem.InvalidateDatabase();
		}
		Assert.AreEqual( path, NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid ) );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void ConflictingLooseCompiledGuidStillHidesPackageOnRescan()
	{
		ResourceHostMode.RequireToolsMode();
		var path = _folder + ".vmat";
		var file = Path.Combine( _assetsPath, path + "_c" );
		var package = Guid.NewGuid();
		var local = Guid.NewGuid();
		var owner = Path.Combine( _assetsPath, _folder + "_owner.vmat" );
		try
		{
			Link( path + "_c", MaterialTarget( "white", package ) );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			File.WriteAllText( owner, "{}" );
			File.WriteAllText( owner + ".meta", $$"""{"guid":"{{local}}"}""" );
			File.Copy( MaterialTarget( "default_line", local ), file );
			NativeEngine.g_pResourceSystem.InvalidateDatabase();
			Assert.AreEqual( _folder + "_owner.vmat", NativeEngine.g_pResourceSystem.ResolveGuidToPath( local ) );
			Assert.IsFalse( NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out _ ) );
			Assert.IsTrue( string.IsNullOrEmpty( NativeEngine.g_pResourceSystem.ResolveGuidToPath( package ) ) );
		}
		finally
		{
			File.Delete( file );
			File.Delete( owner + ".meta" );
			File.Delete( owner );
			NativeEngine.g_pResourceSystem.InvalidateDatabase();
		}
		Assert.AreEqual( path, NativeEngine.g_pResourceSystem.ResolveGuidToPath( package ) );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void ReplacingPackageTextureByGuidSkipsOldWrapper()
	{
		ResourceHostMode.RequireToolsMode();
		var path = $"{_folder}/swap.vtex";
		Texture MountTexture( string fixture, Guid guid )
		{
			Link( path + "_c", CompiledTarget( fixture, guid ) );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			Assert.IsNull( Game.Resources.Get<Texture>( guid ) );
			return Texture.Load( new ResourceId { Guid = guid, Path = path } );
		}

		var original = MountTexture( "dev/materialsystem2utils/pixel.vtex_c", Guid.NewGuid() );
		Assert.IsNotNull( original );
		Unlink( path + "_c" );
		var guid = Guid.NewGuid();
		var replacement = MountTexture( "debug/particleerror.vtex_c", guid );
		Assert.IsNotNull( replacement );
		Assert.AreEqual( guid, replacement.Guid );
		Assert.AreEqual( guid, replacement.SourceGuid );
		GC.KeepAlive( original );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void TraceMaterialLifetimeFollowsGeometry()
	{
		ResourceHostMode.RequireToolsMode();
		var path = $"{_folder}/trace.vmat";
		Link( path + "_c", MaterialTarget( "default_line", Guid.NewGuid() ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

		var reference = TraceAndRelease( path );

		// Skip the normal short retention window without waiting for the cache timer.
		NativeResourceCache.ClearCache();
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		MainThread.RunQueues();
		Assert.IsFalse( reference.IsAlive, "Released geometry should not leave a material pinned." );
	}

	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static WeakReference TraceAndRelease( string path )
	{
		var triangles = MapTrace.ModelTriangles.FromCorners(
			[new( 0, 0, 0 ), new( 1, 0, 0 ), new( 0, 1, 0 ), new( 1, 0, 0 ), new( 1, 1, 0 ), new( 0, 1, 0 )],
			[0, 1], [path, path.ToUpperInvariant()] );
		var slot = triangles.MaterialOf( 0 );
		Assert.AreSame( slot, triangles.MaterialOf( 1 ) );

		Material ReadOnWorker()
		{
			Material result = null;
			var thread = new System.Threading.Thread( () => result = slot.Get() );
			thread.Start();
			thread.Join();
			return result;
		}

		Assert.IsNull( ReadOnWorker() );
		MainThread.RunQueues();
		var material = ReadOnWorker();
		Assert.IsNotNull( material );
		Assert.AreEqual( path, material.ResourcePath );
		Assert.AreSame( material, slot.Get() );
		return new WeakReference( material );
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void DuplicatePackageGuidKeepsPathsSeparate( bool unmountFirst )
	{
		ResourceHostMode.RequireToolsMode();
		var guid = Guid.NewGuid();
		var original = $"{_folder}/original.vmat";
		var second = $"{_folder}/second.vmat";

		Link( original + "_c", MaterialTarget( "white", guid ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		var resident = Material.Load( original );
		Assert.AreEqual( guid, resident.Guid );

		if ( unmountFirst )
			Unlink( original + "_c" );
		Link( second + "_c", MaterialTarget( "default_line", guid ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

		var incoming = Json.Deserialize<Material>( $$"""{"Id":"{{guid}}","Path":"{{second}}"}""" );
		Assert.IsNotNull( incoming );
		Assert.AreNotSame( resident, incoming );
		Assert.AreSame( incoming, Material.Load( second ) );
		var reference = new ResourceId { Guid = guid, Path = second };
		Assert.IsTrue( Game.Resources.TryGetNative<Material>( ref reference, out var cached ) );
		Assert.AreSame( incoming, cached );
		Assert.AreSame( incoming, Material.Load( new ResourceId { Guid = guid, Path = "/" + second } ) );
		Assert.AreSame( incoming, EngineMaterialLoader.FromNative( NativeGlue.Resources.GetMaterial( second, guid ) ) );
		Assert.AreEqual( guid, incoming.Guid );
		Assert.IsFalse( incoming.IsError );
		Assert.AreEqual( Material.Load( "materials/default/default_line.vmat" ).ShaderName, incoming.ShaderName );
		Assert.AreEqual( Material.Load( "materials/default/white.vmat" ).ShaderName, resident.ShaderName );
		Assert.AreNotEqual( resident.ShaderName, incoming.ShaderName );
		Assert.AreEqual( second, incoming.ResourcePath );
		Assert.AreEqual( original, resident.ResourcePath );
		Assert.AreEqual( unmountFirst ? second : original, NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid ) );
		Assert.AreSame( unmountFirst ? incoming : resident, Material.Load( (ResourceId)guid ) );
		if ( !unmountFirst )
		{
			Assert.AreSame( resident, Material.Load( new ResourceId { Path = original, Guid = guid } ) );
			Unlink( original + "_c" );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		}

		Assert.AreSame( incoming, Material.Load( new ResourceId { Path = original, Guid = guid } ) );
		Assert.AreSame( incoming, Game.Resources.Get<Material>( guid ) );
		Assert.AreEqual( second, NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid ) );
		Unlink( second + "_c" );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		Assert.IsTrue( string.IsNullOrEmpty( NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid ) ) );
		Assert.IsNull( Game.Resources.Get<Material>( guid ) );
		Assert.AreEqual( original, resident.ResourcePath );
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void LooseFileOverridesPackageUntilRemoved( bool mountFirst )
	{
		ResourceHostMode.RequireToolsMode();
		var path = _folder + ".vmat";
		var local = Guid.NewGuid();
		var package = Guid.NewGuid();
		var file = Path.Combine( _assetsPath, path );
		void Mount()
		{
			Link( path + "_c", MaterialTarget( "white", package ) );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		}

		if ( mountFirst ) Mount();
		try
		{
			File.Copy( MaterialTarget( "default_line", local ), file + "_c" );
			File.WriteAllText( file + ".meta", $$"""{"guid":"{{local}}"}""" );
			NativeEngine.g_pResourceSystem.NotifyMetaFileChanged( path, true );
			if ( !mountFirst ) Mount();

			Assert.IsTrue( NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out var guid ) );
			Assert.AreEqual( local, guid );
			Assert.IsTrue( string.IsNullOrEmpty( NativeEngine.g_pResourceSystem.ResolveGuidToPath( package ) ) );
			NativeEngine.g_pResourceSystem.InvalidateDatabase();
			Assert.IsTrue( NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out guid ) );
			Assert.AreEqual( local, guid );

			File.Delete( file + ".meta" );
			NativeEngine.g_pResourceSystem.NotifyMetaFileChanged( path, false );
			Assert.IsTrue( NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out guid ) );
			Assert.AreEqual( local, guid );
			Assert.IsTrue( string.IsNullOrEmpty( NativeEngine.g_pResourceSystem.ResolveGuidToPath( package ) ) );
		}
		finally
		{
			File.Delete( file + "_c" );
			File.Delete( file + ".meta" );
			NativeEngine.g_pResourceSystem.NotifyMetaFileChanged( path, false );
		}

		Assert.IsTrue( NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out var restored ) );
		Assert.AreEqual( package, restored );
		Assert.AreEqual( path, NativeEngine.g_pResourceSystem.ResolveGuidToPath( package ) );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void PackageGuidDoesNotRedirectLocalMaterial()
	{
		ResourceHostMode.RequireToolsMode();
		// Use a fresh local file: the test host switches to tools mode after boot, so a built-in material may predate it.
		var localPath = $"{_folder}/local.vmat";
		var folder = Path.Combine( _assetsPath, _folder );
		Directory.CreateDirectory( folder );
		var localGuid = Guid.NewGuid();
		File.Copy( MaterialTarget( "white", localGuid ), Path.Combine( _assetsPath, localPath + "_c" ) );
		File.WriteAllText( Path.Combine( _assetsPath, localPath + ".meta" ), Json.Serialize( new { guid = localGuid } ) );
		NativeEngine.g_pResourceSystem.NotifyMetaFileChanged( localPath, true );
		try
		{
			var local = Material.Load( localPath );
			Assert.AreNotEqual( Guid.Empty, local.Guid );
			var linked = $"{_folder}/linked.vmat";
			Link( linked + "_c", MaterialTarget( "default_line", local.Guid ) );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

			var incoming = Material.Load( new ResourceId { Path = linked, Guid = local.Guid } );
			Assert.AreNotSame( local, incoming );
			Assert.AreSame( local, Material.Load( new ResourceId { Path = localPath, Guid = local.Guid } ) );
			Assert.AreNotEqual( local.ShaderName, incoming.ShaderName );
			Assert.AreEqual( localPath, local.ResourcePath );
			Assert.AreSame( local, Material.Load( (ResourceId)local.Guid ) );
			Assert.AreSame( local, Material.Load( new ResourceId { Guid = local.Guid, Path = $"{_folder}/old.vmat" } ) );
			Assert.AreEqual( localPath, NativeEngine.g_pResourceSystem.ResolveGuidToPath( local.Guid ) );

			// A local wrapper registered during the overlap must still use the GUID index.
			Assert.IsTrue( string.IsNullOrEmpty( NativeEngine.g_pResourceSystem.ResolvePackagePath( local.Guid, localPath ) ) );
			Unlink( linked + "_c" );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			Assert.AreSame( local, Game.Resources.Get<Material>( local.Guid ) );
			Assert.AreSame( local, Material.Load( (ResourceId)local.Guid ) );
		}
		finally
		{
			Directory.Delete( folder, recursive: true );
			NativeEngine.g_pResourceSystem.NotifyMetaFileChanged( localPath, false );
		}

	}

	[TestMethod]
	public void ProceduralMaterialDoesNotInheritPackageGuid()
	{
		var path = $"{_folder}/procedural.vmat";
		Link( path + "_c", MaterialTarget( "white", Guid.NewGuid() ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

		var material = Material.Create( path, "shaders/complex.shader", anonymous: false );
		Assert.AreEqual( Guid.Empty, material.Guid );
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void ReplacementUpdatesResidentGuid( bool hasGuid )
	{
		ResourceHostMode.RequireToolsMode();
		var path = $"{_folder}/replaced.vmat";
		var guid = Guid.NewGuid();
		Link( path + "_c", MaterialTarget( "white", guid ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		Assert.AreEqual( path, NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid ) );

		var resident = Material.Load( path );
		Assert.AreEqual( guid, resident.Guid );
		var replacement = hasGuid ? Guid.NewGuid() : Guid.Empty;
		Unlink( path + "_c" );
		Link( path + "_c", MaterialTarget( "default_line", replacement ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		Assert.IsTrue( string.IsNullOrEmpty( NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid ) ) );
		Assert.AreEqual( hasGuid, NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out _ ) );
		Assert.AreSame( resident, Material.Load( path ) );
		Assert.AreEqual( replacement, resident.Guid );
	}

	string MaterialTarget( string name, Guid guid ) => CompiledTarget( $"materials/default/{name}.vmat_c", guid );

	string CompiledTarget( string fixture, Guid guid )
	{
		var engine = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" );
		var bytes = File.ReadAllBytes( Path.Combine( engine, "core", fixture ) );

		// These fixtures have a GUID block first. Its data offset is relative to the offset field.
		var block = 8 + BitConverter.ToInt32( bytes, 8 );
		Assert.IsTrue( bytes.AsSpan( block, 4 ).SequenceEqual( "GUID"u8 ) );
		var offset = block + 4;
		guid.TryWriteBytes( bytes.AsSpan( offset + BitConverter.ToInt32( bytes, offset ), 16 ) );

		var target = Path.Combine( _targets, Path.GetFileName( fixture ) );
		File.WriteAllBytes( target, bytes );
		return target;
	}

	[TestMethod]
	public void FailedModelReloadRefreshesDrawsAndRecovers() => CheckFailedModelReload();

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void FailedModelReloadRefreshesDrawsInTools()
	{
		ResourceHostMode.RequireToolsMode();
		CheckFailedModelReload();
	}

	void CheckFailedModelReload()
	{
		var path = ResidentModel( "draws", 3 );
		var model = Model.Load( path );
		var world = new SceneWorld();
		try
		{
			var instance = new SceneModel( world, model, Transform.Zero );
			var draws = new List<SceneObjectDraw>();
			instance.GetDraws( draws );
			Assert.AreEqual( 3, draws.Count );

			instance.UpdateToBindPose();
			var original = instance.RenderBoneBoxes;
			Assert.IsFalse( original.IsEmpty );

			Link( path + "_c", WriteTarget( "broken.vmdl_c", 0 ) );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

			Assert.IsTrue( model.IsError );
			model.native.GetTotalMeshCounts( out _, out _, out var count );
			Assert.IsTrue( count > 0 );
			Assert.AreNotEqual( 3, count );
			Assert.AreEqual( count, model.MeshInfo.TotalDrawCalls );
			Assert.AreEqual( count, SceneObject.ModelDraws.For( model ).Draws.Length );
			instance.GetDraws( draws );
			Assert.AreEqual( count, draws.Count );
			instance.UpdateToBindPose();
			var fallback = instance.RenderBoneBoxes;
			Assert.IsFalse( original == fallback );

			Unlink( path + "_c" );
			Link( path + "_c", WriteTarget( "repaired.vmdl_c", 5 ) );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			Assert.IsFalse( model.IsError );
			instance.GetDraws( draws );
			Assert.AreEqual( 5, draws.Count );
			instance.UpdateToBindPose();
			Assert.IsFalse( instance.RenderBoneBoxes.IsEmpty );
			Assert.IsFalse( instance.RenderBoneBoxes == fallback );
			var second = new SceneModel( world, model, Transform.Zero );
			second.UpdateToBindPose();
			Assert.IsTrue( instance.RenderBoneBoxes == second.RenderBoneBoxes );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void NewLinkReloadsResidentResource()
	{
		var path = ResidentModel( "a", 3 );

		Link( path + "_c", WriteTarget( "b.vmdl_c", 5 ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

		Assert.AreEqual( 5, DrawCalls( path ) );
	}

	/// <summary>
	/// The same resource queued several times in one drain (its source file, its _c, and a second
	/// package linking the same _c) still ends up reloaded from the link.
	/// </summary>
	[TestMethod]
	public void NameQueuedTwiceInOneDrainReloads()
	{
		var path = ResidentModel( "a", 3 );
		var target = WriteTarget( "b.vmdl_c", 5 );

		Link( path, WriteTarget( "b.vmdl", 0 ) );
		Link( path + "_c", target );
		Link( path + "_c", target );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

		Assert.AreEqual( 5, DrawCalls( path ) );
	}

	/// <summary>
	/// A compiled link still publishes its GUID when the source was queued first.
	/// A loose override added before the next batch must then win.
	/// </summary>
	[TestMethod]
	public void CompiledGuidChecksLooseFoldersAgainOnRemount()
	{
		var path = $"{_folder}/nested/test.vmdl";
		var sibling = $"{_folder}/nested/other.vmdl_c";
		var target = Path.Combine( _targets, "test.vmdl_c" );
		var otherTarget = Path.Combine( _targets, "other.vmdl_c" );
		var linked = Guid.NewGuid();
		var loose = Guid.NewGuid();

		File.WriteAllBytes( target, CompiledResource( linked ) );
		File.WriteAllBytes( otherTarget, CompiledResource( Guid.NewGuid() ) );
		var source = WriteTarget( "test.vmdl", 0 );
		Link( path, source );
		Link( path + "_c", target );
		Link( sibling, otherTarget );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

		Assert.IsTrue( NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out var guid ) );
		Assert.AreEqual( linked, guid );

		var folder = Path.Combine( _assetsPath, _folder );
		Directory.CreateDirectory( Path.Combine( folder, "nested" ) );
		try
		{
			File.WriteAllBytes( Path.Combine( _assetsPath, path + "_c" ), CompiledResource( loose ) );

			// Runtime identity follows the file currently visible through GAME, without a cached map.
			Unlink( path );
			Link( path, source );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

			Assert.IsTrue( NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out guid ) );
			Assert.AreEqual( loose, guid );

			Unlink( path + "_c" );
			Unlink( sibling );
			Link( path + "_c", target );
			Link( sibling, otherTarget );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

			Assert.IsTrue( NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out guid ) );
			Assert.AreEqual( loose, guid );
		}
		finally
		{
			Directory.Delete( folder, recursive: true );
		}
	}

	static byte[] CompiledResource( Guid guid )
	{
		var writer = new ResourceWriter();
		writer.RegisterAdditionalBlock( 0x44495547, guid.ToByteArray() );
		return writer.ToArray();
	}

	/// <summary>
	/// Two resources in one drain are both reloaded.
	/// </summary>
	[TestMethod]
	public void EveryQueuedNameReloads()
	{
		var first = ResidentModel( "a", 3 );
		var second = ResidentModel( "c", 4 );

		Link( first + "_c", WriteTarget( "b.vmdl_c", 5 ) );
		Link( second + "_c", WriteTarget( "d.vmdl_c", 6 ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

		Assert.AreEqual( 5, DrawCalls( first ) );
		Assert.AreEqual( 6, DrawCalls( second ) );
	}

	/// <summary>
	/// A client mounts a package the host has started using without reloading resident resources. Whoever asks for
	/// the package with a reload next gets it, instead of the files staying queued for an unrelated mount.
	/// </summary>
	[TestMethod]
	public void PackageMountedWithoutReloadReloadsForNextCaller()
	{
		var path = ResidentModel( "a", 3 );
		var previousPackages = ServerPackages.Current;
		var downloadsField = typeof( ServerPackages ).GetField( "Downloads", BindingFlags.Static | BindingFlags.NonPublic );
		var previousDownloads = downloadsField.GetValue( null );

		try
		{
			_ = new ServerPackages();
			const string ident = "test.deferred";

			// The package as its mount left it: files linked, nothing reloaded
			var package = new PackageManager.ActivePackage();
			typeof( PackageManager.ActivePackage ).GetProperty( nameof( package.FileSystem ) ).SetValue( package, new MemoryFileSystem() );
			typeof( PackageManager.ActivePackage ).GetProperty( nameof( package.Package ) ).SetValue( package, new RemotePackage { Title = "Deferred" } );
			Link( path + "_c", WriteTarget( "b.vmdl_c", 5 ) );
			var downloads = (IDictionary<string, ServerPackages.PackageDownload>)downloadsField.GetValue( null );
			downloads.Add( ident, new ServerPackages.PackageDownload { ident = ident, activePackage = package, IsMounted = true } );

			AsyncPump.RunSynchronously( () => ServerPackages.DownloadAndMount( ident, reloadResources: false ).AsTask() );
			Assert.AreEqual( 3, DrawCalls( path ) );

			AsyncPump.RunSynchronously( () => ServerPackages.DownloadAndMount( ident ).AsTask() );
			Assert.AreEqual( 5, DrawCalls( path ) );

			// An install that finds the package mounted by someone else, and the end of a join, load its resources directly
			var other = ResidentModel( "c", 4 );
			Link( other + "_c", WriteTarget( "d.vmdl_c", 6 ) );
			var found = new ServerPackages.PackageDownload { ident = "test.found", activePackage = package, IsMounted = true };
			AsyncPump.RunSynchronously( () => found.LoadResources() );
			Assert.AreEqual( 6, DrawCalls( other ) );
		}
		finally
		{
			typeof( ServerPackages ).GetProperty( nameof( ServerPackages.Current ) ).SetValue( null, previousPackages );
			downloadsField.SetValue( null, previousDownloads );
		}
	}

	/// <summary>
	/// A model loaded through a link that is then dropped, so it stays resident and the next link to it is new.
	/// Search paths win over links, so it can't come from the project's assets.
	/// </summary>
	string ResidentModel( string name, int drawCalls )
	{
		var path = $"{_folder}/{name}.vmdl";

		Link( path + "_c", WriteTarget( $"{name}_resident.vmdl_c", drawCalls ) );
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		Assert.AreEqual( drawCalls, Model.Load( path ).MeshInfo.TotalDrawCalls );

		Unlink( path + "_c" );
		return path;
	}

	string WriteTarget( string name, int drawCalls )
	{
		var target = Path.Combine( _targets, name );
		File.WriteAllBytes( target, drawCalls > 0 ? CreateModel( drawCalls ).SaveToVmdl() : Array.Empty<byte>() );
		return target;
	}

	void Link( string path, string target )
	{
		NativeEngine.FullFileSystem.AddSymLink( path, "GAME", target );
		_links.Add( path );
	}

	void Unlink( string path )
	{
		NativeEngine.FullFileSystem.RemoveSymLink( path, "GAME" );
		_links.Remove( path );
	}

	static int DrawCalls( string path )
	{
		return Model.FromNative( NativeGlue.Resources.GetModel( path, Guid.Empty ) ).MeshInfo.TotalDrawCalls;
	}

	static Model CreateModel( int drawCalls )
	{
		var material = Material.Load( "materials/default/white.vmat" );
		var mesh = new Mesh( material );
		mesh.CreateVertexBuffer( 3, new Vertex[]
		{
			new() { Position = new Vector3( 0, 0, 0 ), Normal = Vector3.Up },
			new() { Position = new Vector3( 32, 0, 0 ), Normal = Vector3.Up },
			new() { Position = new Vector3( 0, 32, 0 ), Normal = Vector3.Up }
		} );
		mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 } );
		mesh.Bounds = new BBox( Vector3.Zero, new Vector3( 32, 32, 0 ) );
		for ( int i = 1; i < drawCalls; i++ )
			mesh.AddSubMesh( material, 0, 3, 0, 3 );

		return Model.Builder.AddMesh( mesh ).Create();
	}
}
