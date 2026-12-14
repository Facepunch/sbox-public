using Borealis.Source2.World;

namespace Sandbox.Mounting.Source2;

sealed partial class WorldScene : SceneLoader<Source2Mount>
{
	readonly Content parent;
	readonly string archive;
	readonly bool packed;
	Content local;
	bool invalidArchive;
	string folder;
	readonly List<Model> models = [];
	PhysicsGroupDescription physics;

	string ResourcePrefix => $"source2/{Host.Ident}/{RelativePath}";

	public WorldScene( Content parent, string archive, bool packed )
	{
		this.parent = parent;
		this.archive = archive;
		this.packed = packed;

		// A child lookup can open the archive on a worker before a scene is ever built.
		// Subscribe before publication so shutdown can't miss an in-flight open.
		ShutdownActions += () =>
		{
			lock ( this ) local?.Dispose();
		};
	}

	protected override Task<object> LoadAsync() => Open() ? base.LoadAsync() : Task.FromResult<object>( null );

	protected override void BuildScene()
	{
		var files = local.Archives;
		var world = WorldFile.Load( files, $"{folder}/world.vwrld" );
		var root = new GameObject( true, Name );
		LoadLighting( root.Scene, world );
		var geometry = new GameObject( true, "World" ) { Parent = root, IsStatic = true };
		geometry.Tags.Add( "world" );
		physics = ReadPhysics();
		if ( physics is not null )
		{
			// Make collision available to the mount while it places entities.
			using var batch = CallbackBatch.Isolated();
			var collider = geometry.AddComponent<PhysicsCollider>( false );
			collider.Static = true;
			collider.Physics = physics;
			collider.Enabled = true;
		}

		// Other lumps belong to layers that the game enables as it runs.
		foreach ( var path in world.EntityLumps )
		{
			var lump = EntityLump.Load( files, path );
			var name = string.IsNullOrEmpty( lump.LumpName ) ? System.IO.Path.GetFileNameWithoutExtension( path ) : lump.LumpName;
			if ( name != "default_ents" ) continue;
			var lighting = new ProbeLighting( this );
			var entities = lump.Entities.Select( entity => ResolveEntity( entity, lighting ) ).ToArray();
			Host.CreateMapEntities( root, entities );
		}

		// Procedural models made by the mount need to live as long as the serialized scene.
		foreach ( var renderer in root.GetComponentsInChildren<ModelRenderer>( true ) )
		{
			if ( renderer.Model is { IsProcedural: true } model ) models.Add( model );
		}

		var probes = root.GetComponentsInChildren<LightProbeVolume>( true )
			.Where( p => p.Enabled && p.Handshake != 0 && p.Texture is { IsError: false } )
			.Select( p => new Borealis.LightProbeVolume
			{
				Transform = p.WorldTransform,
				BoxMins = p.Bounds.Mins,
				BoxMaxs = p.Bounds.Maxs,
				RenderPriority = p.Priority,
				Handshake = p.Handshake
			} ).ToList();
		foreach ( var node in world.Nodes )
		{
			foreach ( var obj in node.SceneObjects ) AddObject( geometry, obj, probes );
			foreach ( var aggregate in node.Aggregates ) AddAggregate( geometry, aggregate, probes );
		}
	}

	protected override void OnSceneUnloaded()
	{
		models.Clear();
		lightingTextures.Clear();
		physics = null;
	}

	// Only the scene is indexed. Its own files are resolved as children of the scene, so
	// two maps can supply the same material name without modifying the global search path.
	bool Open()
	{
		lock ( this )
		{
			if ( IsShutdown || parent.IsDisposed || invalidArchive ) return false;
			if ( local is not null ) return true;
			Content source = null;
			try
			{
				source = new Content( Host, Path, parent );
				const string suffix = "/world.vwrld_c";
				var worlds = source.AddArchive( archive, packed ).Where( x => x.EndsWith( suffix, StringComparison.OrdinalIgnoreCase ) );
				if ( worlds.Take( 2 ).ToArray() is not [var world] )
				{
					// An archive without a unique world stays a miss until the mount is refreshed.
					invalidArchive = true;
					return false;
				}

				folder = world[..^suffix.Length];
				if ( Parent is null && Host.GetMapDependencyArchive( Name, folder ) is { } dependency && Host.Files.FileExists( dependency ) )
					source.AddArchive( dependency );
				local = source;
				source = null;
				return !IsShutdown;
			}
			finally
			{
				source?.Dispose();
			}
		}
	}

	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = default;
		// A referenced world is a separate VPK, either embedded in this map or
		// installed relative to the game's maps directory. Only the parent is indexed.
		if ( Parent is null && name.StartsWith( "maps/", StringComparison.Ordinal ) && name.EndsWith( ".scene", StringComparison.Ordinal ) )
		{
			if ( !Open() ) return null;
			type = ResourceType.Scene;
			var path = System.IO.Path.ChangeExtension( name, ".vpk" );
			if ( local.Contains( path ) ) return new WorldScene( local, path, true );
			if ( packed || path.Contains( ':' ) ) return null;

			var external = System.IO.Path.Join( System.IO.Path.GetDirectoryName( archive ), path["maps/".Length..] );
			return Host.Files.FileExists( external ) ? new WorldScene( local, external, false ) : null;
		}

		if ( name.EndsWith( ".vpost.vmat", StringComparison.OrdinalIgnoreCase ) )
		{
			var profile = name[..^5];
			if ( !Open() || !local.Contains( profile + "_c", includeParents: true ) ) return null;
			type = ResourceType.Material;
			return new PostProcessLoader( local, profile );
		}

		var file = name + "_c";
		var kind = Content.ResourceKind( System.IO.Path.GetExtension( file.AsSpan() ).TrimStart( '.' ) );
		if ( kind is not (ResourceType.Model or ResourceType.Material or ResourceType.Texture or ResourceType.Sound) ) return null;
		if ( !Open() || !local.Contains( file ) ) return null;
		type = kind.Value;
		return local.CreateLoader( type, file );
	}

	string ProfilePath( string path )
	{
		path = path.Replace( '\\', '/' ).TrimStart( '/' );
		return local.Contains( path + "_c", includeParents: true ) ? $"{Path}/{path}.vmat" : null;
	}

	MapLoader.ObjectEntry ResolveEntity( MapEntity entity, ProbeLighting lighting )
	{
		var values = new Dictionary<uint, string>( entity.Count );
		foreach ( var (key, value) in entity.Values )
		{
			values[key] = value is string path ? System.IO.Path.GetExtension( path.AsSpan() ) switch
			{
				".vmap" when Parent is null => $"{Path}/{System.IO.Path.ChangeExtension( path, ".scene" ).Replace( '\\', '/' )}",
				".vpost" => ProfilePath( path ),
				".vmdl" => local.FindDependency( path, ResourceType.Model ),
				".vmat" => local.FindDependency( path, ResourceType.Material ),
				".vtex" => local.FindDependency( path, ResourceType.Texture ),
				".vsnd" => local.FindDependency( path, ResourceType.Sound ),
				_ => path
			} : MapEntity.Format( value );
		}
		lighting.Resolve( entity, values );
		return new MapLoader.ObjectEntry( values );
	}
}
