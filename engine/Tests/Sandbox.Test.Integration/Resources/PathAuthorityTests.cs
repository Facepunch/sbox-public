using Borealis.Source2.Resources;
using Sandbox.Engine;
using Sandbox.Resources;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace ResourceTests;

/// <summary>
/// Outside the editor a reference's path names its resource: a stale GUID, or one another file also carries, doesn't
/// redirect it, and a GUID alone only finds resources already loaded. Nothing scans the installation for GUIDs. The
/// editor's GUID resolution is in <see cref="GuidTests"/> (ToolsMode).
/// </summary>
[TestClass]
public class PathAuthorityTests
{
	string _assetsPath;
	string _folder;

	[TestInitialize]
	public void TestInitialize()
	{
		ResourceHostMode.RequireRuntime();

		Project.Clear();
		var project = Project.AddFromFile( "unittest/addons/resources/.sbproj" );
		_assetsPath = project.GetAssetsPath();

		_folder = $"rc_path_{Guid.NewGuid():N}";
		Directory.CreateDirectory( Path.Combine( _assetsPath, _folder ) );

		NativeEngine.FullFileSystem.AddProjectPath( "unittest", Project.NativeSearchPath( _assetsPath ) );

		GlobalContext.Current.FileMount = new AggregateFileSystem();
		FileSystem.Mounted.Mount( new LocalFileSystem( _assetsPath ) );
	}

	[TestCleanup]
	public void TestCleanup()
	{
		if ( _folder is null ) return;

		Project.Clear();
		Directory.Delete( Path.Combine( _assetsPath, _folder ), recursive: true );
	}

	[TestMethod]
	public void ValidPathWinsOverStaleOrForeignGuid()
	{
		var aPath = $"{_folder}/a.scene";
		var bPath = $"{_folder}/b.scene";
		var aGuid = Guid.NewGuid();
		var bGuid = Guid.NewGuid();
		WriteScene( aPath, aGuid );
		WriteScene( bPath, bGuid );
		LoadAll();

		var a = ResourceLibrary.Get<SceneFile>( aPath );
		var b = ResourceLibrary.Get<SceneFile>( bPath );
		Assert.IsNotNull( a );
		Assert.IsNotNull( b );
		Assert.AreEqual( aGuid, a.Guid, "The GUID the compiled file carries" );

		// A GUID nothing has, and one another loaded file has: the path decides either way
		Assert.AreSame( a, Game.Resources.Get( typeof( SceneFile ), new ResourceId { Guid = Guid.NewGuid(), Path = aPath } ) );
		Assert.AreSame( a, Game.Resources.Get( typeof( SceneFile ), new ResourceId { Guid = bGuid, Path = aPath } ) );
		Assert.AreEqual( aPath, new ResourceId { Guid = bGuid, Path = aPath }.ResolvePath() );

		// As serialized references do
		Assert.AreSame( a, Json.Deserialize<SceneFile>( $$"""{"Id":"{{bGuid}}","Path":"{{aPath}}"}""" ) );
	}

	[TestMethod]
	public void DuplicateGuidsKeepTheirOwnPaths()
	{
		var aPath = $"{_folder}/dup_a.scene";
		var bPath = $"{_folder}/dup_b.scene";
		var guid = Guid.NewGuid();
		WriteScene( aPath, guid );
		WriteScene( bPath, guid );
		LoadAll();

		var a = ResourceLibrary.Get<SceneFile>( aPath );
		var b = ResourceLibrary.Get<SceneFile>( bPath );
		Assert.IsNotNull( a );
		Assert.IsNotNull( b );
		Assert.AreNotSame( a, b );

		// Neither is given a made-up GUID: both keep the one their content carries
		Assert.AreEqual( guid, a.Guid );
		Assert.AreEqual( guid, b.Guid );

		Assert.AreSame( a, Game.Resources.Get( typeof( SceneFile ), new ResourceId { Guid = guid, Path = aPath } ) );
		Assert.AreSame( b, Game.Resources.Get( typeof( SceneFile ), new ResourceId { Guid = guid, Path = bPath } ) );

		var reference = JsonNode.Parse( Json.Serialize( b ) ).AsObject();
		Assert.AreEqual( bPath, reference["Path"].GetValue<string>() );
		Assert.AreEqual( guid, reference["Id"].GetValue<Guid>() );
		Assert.AreSame( b, Json.Deserialize<SceneFile>( reference.ToJsonString() ) );

		// A GUID alone can't tell them apart, but still finds one of them
		var byGuid = Game.Resources.Get( typeof( SceneFile ), new ResourceId { Guid = guid } );
		Assert.IsTrue( ReferenceEquals( byGuid, a ) || ReferenceEquals( byGuid, b ) );
	}

	[TestMethod]
	public void GuidOnlyFindsLoadedResourcesWithoutDiscovery()
	{
		var knownPath = $"{_folder}/known.scene";
		var knownGuid = Guid.NewGuid();
		WriteScene( knownPath, knownGuid );
		LoadAll();

		var known = ResourceLibrary.Get<SceneFile>( knownPath );
		Assert.IsNotNull( known );
		Assert.AreSame( known, Game.Resources.Get( typeof( SceneFile ), new ResourceId { Guid = knownGuid } ) );
		Assert.AreEqual( knownPath, new ResourceId { Guid = knownGuid }.ResolvePath() );
		Assert.AreEqual( knownPath, new ResourceId { Guid = knownGuid, Path = knownPath }.ResolvePath() );

		// On disk but not loaded: a GUID alone doesn't go looking for it
		var unloadedPath = $"{_folder}/unloaded.scene";
		var unloadedGuid = Guid.NewGuid();
		WriteScene( unloadedPath, unloadedGuid );
		Assert.IsNull( Game.Resources.Get( typeof( SceneFile ), new ResourceId { Guid = unloadedGuid } ) );
		Assert.IsNull( new ResourceId { Guid = unloadedGuid }.ResolvePath() );

		var promise = GameResource.GetPromise( typeof( SceneFile ), new ResourceId { Guid = unloadedGuid } );
		Assert.IsNotNull( promise );
		Assert.IsTrue( string.IsNullOrEmpty( promise.ResourcePath ), "Nothing discovered the GUID's path" );

		// Loading the file that carries the GUID fulfils the GUID-only promise
		LoadAll();
		Assert.AreSame( promise, ResourceLibrary.Get<SceneFile>( unloadedPath ) );
		Assert.AreEqual( unloadedPath, promise.ResourcePath );

		Assert.IsNull( Game.Resources.Get( typeof( SceneFile ), new ResourceId { Guid = Guid.NewGuid() } ), "A GUID nothing carries" );
	}

	[TestMethod]
	public void StalePathDoesNotFollowItsGuid()
	{
		var stalePath = $"{_folder}/stale.scene";
		var currentPath = $"{_folder}/current.scene";
		var guid = Guid.NewGuid();
		WriteScene( currentPath, guid );

		var promise = GameResource.GetPromise( typeof( SceneFile ), new ResourceId { Guid = guid, Path = stalePath } );
		Assert.AreEqual( stalePath, promise.ResourcePath );

		LoadAll();

		var current = ResourceLibrary.Get<SceneFile>( currentPath );
		Assert.IsNotNull( current );
		Assert.AreNotSame( promise, current, "The file at the current path is its own resource" );
		Assert.AreEqual( stalePath, promise.ResourcePath, "A reference's path is never rewritten by its GUID" );
		Assert.AreSame( current, Game.Resources.Get( typeof( SceneFile ), new ResourceId { Guid = guid } ), "A loaded file takes a GUID over from an unbound promise" );
	}

	[TestMethod]
	public void NativeReferenceLoadsItsPathDespiteStaleGuid()
	{
		var model = Model.Load( new ResourceId { Guid = Guid.NewGuid(), Path = "model.vmdl" } );
		Assert.IsNotNull( model );
		Assert.IsFalse( model.IsError );
		Assert.AreEqual( "model.vmdl", model.ResourcePath );
		Assert.AreSame( model, Model.Load( "model.vmdl" ) );

		var missing = Model.Load( new ResourceId { Guid = Guid.NewGuid() } );
		Assert.IsTrue( missing is null || missing.IsError, "A GUID-only reference to nothing loaded finds nothing" );
	}

	void LoadAll() => ResourceLoader.LoadAllGameResource( FileSystem.Mounted, reloadExisting: true );

	[TestMethod]
	public void NativeCacheHitRegistersItsIdentityInTheCurrentContext()
	{
		var model = Model.Load( "models/dev/sphere.vmdl" );
		Assert.IsFalse( model.IsError );
		Assert.AreNotEqual( Guid.Empty, model.Guid );
		Game.Resources.Unregister( model );
		Assert.AreSame( model, Model.Load( model.ResourcePath ) );
		Assert.AreSame( model, Model.Load( new ResourceId { Guid = model.Guid } ) );
	}

	/// <summary>
	/// A copy of the fixture scene at <paramref name="relativePath"/>, carrying <paramref name="guid"/> in its GUID block as
	/// compiled resources do. No .meta: only the editor reads those.
	/// </summary>
	void WriteScene( string relativePath, Guid guid )
	{
		var source = File.ReadAllBytes( Path.Combine( _assetsPath, "test.scene_c" ) );
		File.WriteAllBytes( Path.Combine( _assetsPath, relativePath + "_c" ), WithGuid( source, guid ) );
	}

	static byte[] WithGuid( byte[] compiled, Guid guid )
	{
		var file = ResourceFile.Read( compiled );
		var writer = new ResourceWriter { ResourceVersion = (ushort)file.ResourceVersion };

		// Block indices stay as they were: the GUID block goes last
		foreach ( var (type, offset, size) in file.Entries )
		{
			if ( type == "GUID" ) continue;
			writer.RegisterAdditionalBlock( BlockId( type ), compiled.AsSpan( offset, size ).ToArray() );
		}

		writer.RegisterAdditionalBlock( BlockId( "GUID" ), guid.ToByteArray() );
		if ( compiled.Length > file.HeaderSize ) writer.SetStreamingData( compiled[file.HeaderSize..] );
		return writer.ToArray();
	}

	static uint BlockId( string type ) => BinaryPrimitives.ReadUInt32LittleEndian( Encoding.ASCII.GetBytes( type ) );
}
