using Sandbox.Diagnostics;
using Sandbox.Engine;
using Sandbox.Resources;
using System;
using System.IO;
using System.Text.Json.Nodes;
using Sandbox.ModelEditor.Nodes;

namespace ResourceTests;

/// <summary>
/// The editor's GUID resolution (tests tagged ToolsMode, run with SBOX_TEST_TOOLS_MODE=1) and resource reloads either host
/// does. The game's path-authoritative resolution is in <see cref="PathAuthorityTests"/>.
/// </summary>
[TestClass]
public class GuidTests
{
	string _assetsPath;
	string _testPath;

	static bool _databaseBuilt;

	[ClassInitialize]
	public static void ClassInitialize( TestContext context )
	{
		_databaseBuilt = false;
	}

	[TestInitialize]
	public void TestInitialize()
	{
		Logging.Enabled = true;
		Project.Clear();

		var project = Project.AddFromFile( "unittest/addons/resources/.sbproj" );
		_assetsPath = project.GetAssetsPath();

		// create a unique subfolder for this run so we don't have to worry about leftover shit
		var testName = $"rc_test_{System.Guid.NewGuid():N}";
		_testPath = System.IO.Path.Combine( _assetsPath, testName );
		System.IO.Directory.CreateDirectory( _testPath );

		NativeEngine.FullFileSystem.AddProjectPath( "unittest", Project.NativeSearchPath( _assetsPath ) );

		// Rebuild the guid mappings once so they include the fixtures. A rebuild rescans
		// everything mounted (~0.5s), and later tests only add files in their own new folder
		// with new guids, which they register themselves.
		if ( !_databaseBuilt )
		{
			NativeEngine.g_pResourceSystem.InvalidateDatabase();
			_databaseBuilt = true;
		}

		GlobalContext.Current.FileMount = new AggregateFileSystem();
		FileSystem.Mounted.Mount( new LocalFileSystem( _assetsPath ) );

		ResourceLoader.LoadAllGameResource( FileSystem.Mounted, reloadExisting: true );
	}

	[TestCleanup]
	public void TestCleanup()
	{
		Project.Clear();

		System.IO.Directory.Delete( _testPath, recursive: true );
	}

	/// <summary>
	/// Can fetch by GUID only (no path)
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void GetByGUIDOnly()
	{
		ResourceHostMode.RequireToolsMode();

		ResourceId id = Guid.Parse( "f8646022-0110-4d96-87a4-540659497d24" );

		var resource = Game.Resources.Get( typeof( Resource ), id );
		Assert.IsNotNull( resource, "Couldn't find resource" );
		Assert.AreEqual( resource.ResourcePath, "test.scene" );
	}

	/// <summary>
	/// Using a combo of a valid GUID but an invalid path should still find the resource by GUID
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void FindByValidGuid()
	{
		ResourceHostMode.RequireToolsMode();

		ResourceId id = new()
		{
			Guid = Guid.Parse( "f8646022-0110-4d96-87a4-540659497d24" ),
			Path = "missing.scene"
		};

		var resource = Game.Resources.Get( typeof( Resource ), id );
		Assert.IsNotNull( resource, "Couldn't find resource" );
		Assert.AreEqual( resource.Guid, Guid.Parse( "f8646022-0110-4d96-87a4-540659497d24" ) );
	}

	/// <summary>
	/// Using a combo of a valid GUID but an invalid path should still find the resource by GUID
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void GetByPathOnly()
	{
		ResourceHostMode.RequireToolsMode();

		ResourceId id = "test.scene";

		var resource = Game.Resources.Get( typeof( Resource ), id );
		Assert.IsNotNull( resource, "Couldn't find resource" );
		Assert.AreEqual( resource.Guid, Guid.Parse( "f8646022-0110-4d96-87a4-540659497d24" ) );
	}

	/// <summary>
	/// Using a combo of an invalid Guid but a valid path should still find the resource by path
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void FindByValidPath()
	{
		ResourceHostMode.RequireToolsMode();

		ResourceId id = new()
		{
			Guid = Guid.NewGuid(),
			Path = "test.scene"
		};

		var resource = Game.Resources.Get( typeof( Resource ), id );
		Assert.IsNotNull( resource, "Couldn't find resource" );
		Assert.AreEqual( resource.Guid, Guid.Parse( "f8646022-0110-4d96-87a4-540659497d24" ) );
	}

	/// <summary>
	/// Can fetch by GUID only (no path)
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void Native_FindByGuidOnly()
	{
		ResourceHostMode.RequireToolsMode();

		ResourceId id = Guid.Parse( "8288cd80-e793-44ba-a9d6-10503d715b7f" );

		var resource = Model.Load( id );
		Assert.IsNotNull( resource, "Couldn't find resource" );
		Assert.AreEqual( resource.ResourcePath, "model.vmdl" );
	}

	/// <summary>
	/// Using a combo of a valid GUID but an invalid path should still find the resource by GUID
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void Native_FindByValidGuid()
	{
		ResourceHostMode.RequireToolsMode();

		ResourceId id = new()
		{
			Guid = Guid.Parse( "8288cd80-e793-44ba-a9d6-10503d715b7f" ),
			Path = "missing.vmdl"
		};

		var resource = Model.Load( id );
		Assert.IsNotNull( resource, "Couldn't find resource" );
		Assert.AreEqual( resource.ResourcePath, "model.vmdl" );
	}

	/// <summary>
	/// Can fetch by path only (no GUID)
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void Native_FindByPathOnly()
	{
		ResourceHostMode.RequireToolsMode();

		ResourceId id = "model.vmdl";

		var resource = Model.Load( id );
		Assert.IsNotNull( resource, "Couldn't find resource" );
		Assert.AreEqual( resource.Guid, Guid.Parse( "8288cd80-e793-44ba-a9d6-10503d715b7f" ) );
	}

	/// <summary>
	/// Using a combo of an invalid Guid but a valid path should still find the resource by path
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void Native_FindByValidPath()
	{
		ResourceHostMode.RequireToolsMode();

		ResourceId id = new()
		{
			Guid = Guid.NewGuid(),
			Path = "model.vmdl"
		};

		var resource = Model.Load( id );
		Assert.IsNotNull( resource, "Couldn't find resource" );
		Assert.AreEqual( resource.Guid, Guid.Parse( "8288cd80-e793-44ba-a9d6-10503d715b7f" ) );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void CompiledOnlyModelStaysPathOnlyAcrossScans()
	{
		ResourceHostMode.RequireToolsMode();

		var path = $"{Path.GetFileName( _testPath )}/cloud.vmdl";
		File.WriteAllBytes( Path.Combine( _assetsPath, path + "_c" ), CreateAggregateModel( 1 ).SaveToVmdl() );
		var json = Json.Serialize( new ResourceId { Path = path, Guid = Guid.NewGuid() } );

		string Save( string input )
		{
			Assert.AreEqual( Guid.Empty, Editor.NativeAsset.ResolveGuid( path + "_c", null ) );
			Assert.IsFalse( NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out _ ) );

			var model = Json.Deserialize<Model>( input );
			Assert.IsFalse( model.IsError );
			var result = Json.Serialize( model );
			UnloadModel( model );
			return result;
		}

		var saved = Save( json );
		Assert.AreEqual( path, JsonNode.Parse( saved ).GetValue<string>() );
		NativeEngine.g_pResourceSystem.InvalidateDatabase();
		Assert.AreEqual( saved, Save( saved ) );
	}

	[DataTestMethod]
	[DataRow( "models/dev/plane.vmdl" )]
	[DataRow( "models/editor/ground_node.vmdl" )]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void CoreModelKeepsStoredGuid( string path )
	{
		ResourceHostMode.RequireToolsMode();

		var engine = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" );
		var meta = new Editor.MetaData( Path.Combine( engine, "core", path + ".meta" ) );
		var guid = meta.Get<Guid>( "guid" );
		Assert.AreNotEqual( Guid.Empty, guid );
		Assert.AreEqual( guid, Editor.NativeAsset.ResolveGuid( path + "_c", null ) );

		var model = Model.Load( new ResourceId { Path = path, Guid = Guid.NewGuid() } );
		Assert.IsFalse( model.IsError );
		Assert.AreEqual( guid, JsonNode.Parse( Json.Serialize( model ) )["Id"].GetValue<Guid>() );
	}

	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void SourceModelPersistsGuidForCompiledLookup()
	{
		ResourceHostMode.RequireToolsMode();

		var path = $"{Path.GetFileName( _testPath )}/source.vmdl";
		File.WriteAllBytes( Path.Combine( _assetsPath, path + "_c" ), CreateAggregateModel( 1 ).SaveToVmdl() );
		var meta = new Editor.MetaData( Path.Combine( _assetsPath, path + ".meta" ) );
		var guid = Editor.NativeAsset.ResolveGuid( path, meta );
		Assert.AreNotEqual( Guid.Empty, guid );
		Assert.AreEqual( guid, meta.Get<Guid>( "guid" ) );

		NativeEngine.g_pResourceSystem.InvalidateDatabase();
		Assert.AreEqual( guid, Editor.NativeAsset.ResolveGuid( path + "_c", null ) );
		Assert.AreEqual( guid, Editor.NativeAsset.ResolveGuid( path, meta ) );
		var reference = JsonNode.Parse( Json.Serialize( Model.Load( path ) ) );
		Assert.AreEqual( guid, reference["Id"].GetValue<Guid>() );
		Assert.AreEqual( path, reference["Path"].GetValue<string>() );
	}

	[DataTestMethod]
	[DataRow( false )]
	[DataRow( true )]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void BakedModelReferencesRoundTrip( bool unknownGuids )
	{
		ResourceHostMode.RequireToolsMode();

		var folder = Path.GetFileName( _testPath );
		var paths = new[] { $"{folder}/aggregate_0.vmdl", $"{folder}/aggregate_1.vmdl" };
		var guids = new[] { Guid.NewGuid(), Guid.NewGuid() };
		var json = new string[2];
		var bytes = new byte[2][];
		var models = new Model[2];

		for ( int i = 0; i < models.Length; i++ )
		{
			WriteMeta( paths[i], guids[i] );
			File.WriteAllBytes( Path.Combine( _assetsPath, paths[i] + "_c" ), CreateAggregateModel( i + 2 ).SaveToVmdl() );
			MetaChanged( paths[i] );
		}

		for ( int i = 0; i < models.Length; i++ )
		{
			var model = Model.Load( new ResourceId { Guid = guids[i], Path = $"{folder}/stale_{i}.vmdl" } );
			models[i] = model;

			Assert.IsNotNull( model );
			Assert.IsFalse( model.IsError );
			Assert.IsFalse( model.IsProcedural );
			Assert.AreEqual( "sbox_procedural_model.vmdl", model.native.GetModelName() );
			Assert.AreEqual( paths[i], model.ResourcePath );
			Assert.AreEqual( paths[i].FastHash64(), model.ResourceIdLong );
			Assert.AreEqual( guids[i], model.Guid );
			Assert.AreEqual( i + 2, model.MeshInfo.TotalDrawCalls );
			Assert.AreSame( model, Model.Load( paths[i] ) );

			var reference = JsonNode.Parse( Json.Serialize( model ) ).AsObject();
			Assert.AreEqual( paths[i], reference["Path"].GetValue<string>() );
			Assert.AreEqual( guids[i], reference["Id"].GetValue<Guid>() );
			if ( unknownGuids )
				reference["Id"] = Guid.NewGuid();
			json[i] = reference.ToJsonString();
			bytes[i] = Game.TypeLibrary.ToBytes( model );
			Game.Resources.RegisterPath( paths[i] );
		}

		Assert.AreNotEqual( models[0].ResourceIdLong, models[1].ResourceIdLong );
		Assert.IsFalse( bytes[0].SequenceEqual( bytes[1] ) );

		for ( int i = 0; i < models.Length; i++ )
			UnloadModel( models[i] );

		for ( int i = 0; i < models.Length; i++ )
		{
			Assert.IsFalse( Game.Resources.TryGet<Model>( paths[i], out _ ) );
			var restored = Json.Deserialize<Model>( json[i] );
			Assert.AreNotSame( models[i], restored );
			Assert.AreEqual( paths[i], restored.ResourcePath );
			AssertAggregateModel( restored, i + 2 );
			UnloadModel( restored );
		}

		for ( int i = 0; i < models.Length; i++ )
		{
			Assert.IsFalse( Game.Resources.TryGet<Model>( paths[i], out _ ) );
			var restored = Game.TypeLibrary.FromBytes<Model>( bytes[i] );
			Assert.IsNotNull( restored );
			Assert.AreEqual( paths[i], restored.ResourcePath );
			AssertAggregateModel( restored, i + 2 );
			Assert.AreSame( restored, Game.TypeLibrary.FromBytes<Model>( bytes[i] ) );
		}
	}

	[TestMethod]
	public void MaterialAttributesFollowResourceReload()
	{
		var path = $"{Path.GetFileName( _testPath )}/world_mapping.vmat";
		var source = Path.Combine( _assetsPath, path );
		var texture = Material.Load( "materials/default/white.vmat" ).FirstTexture;
		Assert.IsNotNull( texture );
		void WriteMaterial( int width, int height )
		{
			// Reload a compiled fixture directly: compiler startup and texture compilation aren't part of this contract.
			var kv = NativeEngine.EngineGlue.LoadKeyValues3( $$"""
				{
					m_materialName = "{{path}}"
					m_shaderName = "shaders/unlit.shader"
					m_textureParams = [ { m_name = "g_tColor" m_pValue = resource:"{{texture.ResourcePath}}" } ]
					m_textureAttributes = [ { m_name = "RepresentativeTexture" m_pValue = resource:"{{texture.ResourcePath}}" } ]
					m_intAttributes = [
						{ m_name = "WorldMappingWidth" m_nValue = {{width}} },
						{ m_name = "WorldMappingHeight" m_nValue = {{height}} }
					]
				}
				""" );
			try
			{
				Assert.IsFalse( kv.IsNull );
				var writer = new ResourceWriter { ResourceVersion = 1 };
				writer.SetDataBlock( kv.Save() );
				writer.AddExternalReference( texture.ResourcePath );
				File.WriteAllBytes( source + "_c", writer.ToArray() );
			}
			finally { kv.DeleteThis(); }
		}

		WriteMaterial( 128, 64 );
		var material = Material.Load( path );
		Assert.IsNotNull( material );
		var attributes = material.Attributes;
		Assert.AreEqual( 128, attributes.GetInt( "WorldMappingWidth" ) );
		Assert.AreEqual( 64, attributes.GetInt( "WorldMappingHeight" ) );
		var mesh = new PolygonMesh();
		var face = mesh.AddFace(
			mesh.AddVertex( Vector3.Zero ),
			mesh.AddVertex( new Vector3( 96, 0, 0 ) ),
			mesh.AddVertex( new Vector3( 96, 96, 0 ) ),
			mesh.AddVertex( new Vector3( 0, 96, 0 ) ) );
		mesh.AssignMaterialToFaces( [face], material );
		Vector2 AlignToGrid()
		{
			mesh.TextureAlignToGrid( Transform.Zero, face );
			var uvs = mesh.GetFaceTextureCoords( face );
			return new Vector2( uvs.Max( uv => uv.x ) - uvs.Min( uv => uv.x ), uvs.Max( uv => uv.y ) - uvs.Min( uv => uv.y ) );
		}
		Assert.IsTrue( AlignToGrid().AlmostEqual( new Vector2( 0.75f, 1.5f ) ) );

		WriteMaterial( 96, 96 );
		NativeEngine.g_pResourceSystem.ReloadResource( path );
		Assert.AreSame( material, Material.Load( path ) );
		Assert.AreSame( attributes, material.Attributes );
		Assert.AreEqual( 96, attributes.GetInt( "WorldMappingWidth" ) );
		Assert.AreEqual( 96, attributes.GetInt( "WorldMappingHeight" ) );
		Assert.IsTrue( AlignToGrid().AlmostEqual( Vector2.One ) );

		WriteMaterial( 0, 0 );
		NativeEngine.g_pResourceSystem.ReloadResource( path );
		Assert.AreEqual( 0, attributes.GetInt( "WorldMappingWidth" ) );
		Assert.AreEqual( 0, attributes.GetInt( "WorldMappingHeight" ) );
	}

	[TestMethod]
	public void NamedModelReloadsFromDisk()
	{
		var folder = Path.GetFileName( _testPath );
		var path = $"{folder}/named_aggregate.vmdl";
		var temporary = CreateAggregateModel( 3, path );
		Assert.AreSame( temporary, Model.Load( path ) );

		File.WriteAllBytes( Path.Combine( _assetsPath, path + "_c" ), temporary.SaveToVmdl() );
		NativeEngine.g_pResourceSystem.ReloadResource( path );
		var saved = Model.FromNative( NativeGlue.Resources.GetModel( path, Guid.Empty ) );

		Assert.IsNotNull( saved );
		Assert.AreNotSame( temporary, saved );
		Assert.IsFalse( saved.IsProcedural );
		Assert.AreEqual( path, saved.ResourcePath );
		Assert.AreEqual( path, saved.native.GetModelName() );
		UnloadModel( temporary );
		Assert.AreSame( saved, Model.Load( path ) );
		AssertAggregateModel( saved, 3 );
	}

	[TestMethod]
	public void BuilderGameDataSurvivesSavingAndReloading()
	{
		var folder = Path.GetFileName( _testPath );
		var path = $"{folder}/model_game_data.vmdl";
		var temporary = Model.Builder.WithName( path )
			.AddCollisionBox( new Vector3( 8 ) )
			.WithData( new ModelPropData { Health = 75, Explosive = true, ExplosionDamage = 80, ExplosionRadius = 256 } )
			.WithData<ModelBreakPiece[]>( [
				new() { PieceName = "piece", Model = "models/dev/box.vmdl", Offset = new Vector3( 1, 2, 3 ), FadeTime = 20, CollisionTags = "debris" }
			] )
			.Create();

		File.WriteAllBytes( Path.Combine( _assetsPath, path + "_c" ), temporary.SaveToVmdl() );
		NativeEngine.g_pResourceSystem.ReloadResource( path );
		var saved = Model.FromNative( NativeGlue.Resources.GetModel( path, Guid.Empty ) );

		Assert.IsNotNull( saved );
		Assert.AreNotSame( temporary, saved );
		Assert.IsFalse( saved.IsProcedural );
		Assert.AreEqual( 75f, saved.Data.Health );
		Assert.IsTrue( saved.Data.Explosive );
		Assert.AreEqual( 80f, saved.Data.ExplosionDamage );
		Assert.AreEqual( 256f, saved.Data.ExplosionRadius );
		var piece = saved.GetData<ModelBreakPiece[]>().Single();
		Assert.AreEqual( "piece", piece.PieceName );
		Assert.AreEqual( "models/dev/box.vmdl", piece.Model );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), piece.Offset );
		Assert.AreEqual( 20f, piece.FadeTime );
		Assert.AreEqual( "debris", piece.CollisionTags );
	}

	static Model CreateAggregateModel( int drawCalls, string name = null )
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

		return Model.Builder.WithName( name ).AddMesh( mesh ).Create();
	}

	static void AssertAggregateModel( Model model, int drawCalls )
	{
		Assert.IsNotNull( model );
		Assert.IsFalse( model.IsError );
		Assert.AreEqual( drawCalls, model.MeshInfo.TotalDrawCalls );

		var world = new SceneWorld();
		try
		{
			var fragments = Enumerable.Range( 0, drawCalls ).Select( i => new AggregateFragment
			{
				Transform = Transform.Zero,
				BoundsMin = Vector3.Zero,
				BoundsMax = new Vector3( 32, 32, 0 ),
				Tint = Color.White,
				DrawDescriptorIndex = i
			} ).ToArray();
			var aggregate = new SceneAggregateObject( world, model, fragments, true );
			Assert.IsTrue( aggregate.IsValid() );
			aggregate.Delete();
		}
		finally
		{
			world.Delete();
		}
	}

	static void UnloadModel( Model model )
	{
		Game.Resources.Unregister( model );
		NativeResourceCache.Remove( model.native.GetBindingPtr().ToInt64() );
		model.Destroy();
	}

	void WriteVmdl( string relativePath, Guid guid )
	{
		WriteMeta( relativePath, guid );

		var src = File.ReadAllBytes( Path.Combine( _assetsPath, "model.vmdl_c" ) );
		File.WriteAllBytes( Path.Combine( _assetsPath, relativePath + "_c" ), src );
	}

	void WriteMeta( string relativePath, Guid guid )
	{
		File.WriteAllText( Path.Combine( _assetsPath, relativePath + ".meta" ), $"{{\"guid\": \"{guid}\"}}" );
	}

	void DeleteMeta( string relativePath )
	{
		File.Delete( Path.Combine( _assetsPath, relativePath + ".meta" ) );
	}

	/// <summary>
	/// Register a written .meta the way the editor's file watcher does. InvalidateDatabase would
	/// work too but rescans everything mounted; PathReuseAfterRename keeps using it so the full
	/// rebuild stays covered.
	/// </summary>
	static void MetaChanged( string relativePath )
	{
		NativeEngine.g_pResourceSystem.NotifyMetaFileChanged( relativePath, true );
	}

	/// <summary>
	/// After a resource is renamed, its old path must resolve to whatever's there now,
	/// not the resource that used to live there.
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void PathReuseAfterRename()
	{
		ResourceHostMode.RequireToolsMode();

		var folder = Path.GetFileName( _testPath );
		var originalPath = $"{folder}/original.vmdl";
		var renamedPath = $"{folder}/moved.vmdl";

		// 1. create a resource at the original path
		var originalGuid = Guid.NewGuid();
		WriteVmdl( originalPath, originalGuid );

		NativeEngine.g_pResourceSystem.InvalidateDatabase();

		var original = Model.Load( originalPath );
		Assert.IsNotNull( original, "Couldn't load the original resource" );
		Assert.IsFalse( original.IsError, "Original resource shouldn't error" );
		Assert.AreEqual( originalGuid, original.Guid );

		// 2. simulate a rename (same guid, new path)
		DeleteMeta( originalPath );
		WriteVmdl( renamedPath, originalGuid );

		NativeEngine.g_pResourceSystem.InvalidateDatabase();

		var moved = Model.Load( renamedPath );
		Assert.AreSame( original, moved, "Renamed resource should maintain the same Model instance" );
		Assert.AreEqual( renamedPath, moved.ResourcePath, "ResourcePath was not updated after rename" );

		// 3. introduce a new model (with new guid) at the old path
		var newGuid = Guid.NewGuid();
		WriteMeta( originalPath, newGuid );

		NativeEngine.g_pResourceSystem.InvalidateDatabase();

		var newModel = Model.Load( originalPath );
		Assert.IsNotNull( newModel, "Couldn't load the new resource" );
		Assert.AreNotSame( original, newModel, "Path resolved to old model, which isn't at this path anymore" );
		Assert.AreEqual( newGuid, newModel.Guid, "Incorrect GUID for the new model" );
	}

	void WriteScene( string relativePath, Guid guid )
	{
		WriteMeta( relativePath, guid );

		var src = File.ReadAllBytes( Path.Combine( _assetsPath, "test.scene_c" ) );
		File.WriteAllBytes( Path.Combine( _assetsPath, relativePath + "_c" ), src );
	}

	/// <summary>
	/// A path-only promise must adopt any GUID once it becomes known.
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void PathOnlyPromiseAdoptsGuidOnLoad()
	{
		ResourceHostMode.RequireToolsMode();

		var folder = Path.GetFileName( _testPath );
		var relativePath = $"{folder}/promise_test.scene";

		// legacy/path-only reference, resolved before this resource (or its .meta) exists
		var promise = GameResource.GetPromise( typeof( SceneFile ), relativePath );
		Assert.IsNotNull( promise );
		Assert.AreEqual( Guid.Empty, promise.Guid, "Promise shouldn't have a guid yet" );

		// now the resource actually gets created on disk with a real guid, and loaded for real
		var guid = Guid.NewGuid();
		WriteScene( relativePath, guid );

		MetaChanged( relativePath );
		ResourceLoader.LoadAllGameResource( FileSystem.Mounted, reloadExisting: true );

		Assert.AreEqual( guid, promise.Guid, "Promise should have adopted the guid once the resource was loaded" );
		Assert.AreSame( promise, Game.Resources.Get( typeof( SceneFile ), guid ), "Resource should now be indexed by guid too" );
	}

	/// <summary>
	/// A GUID-only promise must adopt the path on load. It also shouldn't do anything weird because it's not got a path.
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void GuidOnlyPromiseResolvesPathOnLoad()
	{
		ResourceHostMode.RequireToolsMode();

		var folder = Path.GetFileName( _testPath );
		var currentPath = $"{folder}/guid_only.scene";

		var guidA = Guid.NewGuid();
		var guidB = Guid.NewGuid();

		// two separate guid-only references, no path attached to either
		var promiseA = GameResource.GetPromise( typeof( SceneFile ), new ResourceId { Guid = guidA } );
		var promiseB = GameResource.GetPromise( typeof( SceneFile ), new ResourceId { Guid = guidB } );

		Assert.AreNotSame( promiseA, promiseB );
		Assert.AreSame( promiseA, Game.Resources.Get( typeof( SceneFile ), guidA ) );
		Assert.AreSame( promiseB, Game.Resources.Get( typeof( SceneFile ), guidB ) );
		Assert.IsNull( Game.Resources.GetByIdLong<SceneFile>( 0 ), "GUID-only promise must not be indexed under a 'no path' key" );

		// now the real resource for guidA gets loaded
		WriteScene( currentPath, guidA );
		MetaChanged( currentPath );
		ResourceLoader.LoadAllGameResource( FileSystem.Mounted, reloadExisting: true );

		Assert.AreSame( promiseA, ResourceLibrary.Get<SceneFile>( currentPath ), "GUID-only promise should adopt the real path once loaded" );
		Assert.AreEqual( currentPath, promiseA.ResourcePath );

		// promiseB is unrelated and untouched
		Assert.AreSame( promiseB, Game.Resources.Get( typeof( SceneFile ), guidB ) );
	}

	/// <summary>
	/// A GUID reference may carry a stale path (eg. a scene saved before the referenced resource was last renamed).
	/// Make sure that gets corrected on load.
	/// </summary>
	[TestMethod]
	[TestCategory( ResourceHostMode.ToolsMode )]
	public void StalePathPromiseCorrectedOnLoad()
	{
		ResourceHostMode.RequireToolsMode();

		var folder = Path.GetFileName( _testPath );
		var stalePath = $"{folder}/gp_stale.scene";
		var currentPath = $"{folder}/gp_current.scene";

		var guid = Guid.NewGuid();
		WriteScene( currentPath, guid );

		MetaChanged( currentPath );

		// reference by guid, but with a stale path that was never actually where this
		// resource lived (eg a saved reference from before a rename)
		ResourceId id = new() { Guid = guid, Path = stalePath };
		var promise = GameResource.GetPromise( typeof( SceneFile ), id );
		Assert.AreEqual( stalePath, promise.ResourcePath, "Sanity: promise should start out at the stale path" );

		ResourceLoader.LoadAllGameResource( FileSystem.Mounted, reloadExisting: true );

		Assert.AreSame( promise, ResourceLibrary.Get<SceneFile>( currentPath ), "Should resolve to the resource's current path, not the stale one supplied" );
		Assert.AreEqual( currentPath, promise.ResourcePath, "Promise's path should have been corrected once the real resource loaded" );
	}

}
