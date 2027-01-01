using System.Text.Json.Nodes;
using System.Threading;
using Sandbox.Clutter;

namespace Editor.TerrainEditor;

/// <summary>
/// The grass, stones and trees to scatter on each terrain preset. Their models come from sbox.game, so the engine doesn't
/// ship them and a project keeps the versions it began with. Each kind is on its own child of the terrain, which has the
/// kind's definition in it to change, and streams in round the camera, so where each plant is isn't saved with the scene.
/// </summary>
static class TerrainPresetClutter
{
	/// <summary>A model to scatter, by its package.</summary>
	sealed record Item( string Package, float Weight, float Size = 1, bool Shadows = false, bool Solid = false );

	/// <summary>A material that some of a kind's models grow on, by their packages, or all of them.</summary>
	sealed record Ground( string Material, float Density = 1, params string[] Only );

	sealed record Kind( string Name, ClutterDefinition.TileSizeOption TileSize, int TileRadius, float Density, float MinScale, float MaxScale )
	{
		public float Height { get; init; }
		public bool OnSlopes { get; init; }
		public float Coverage { get; init; } = 1;
		public float PatchSize { get; init; }
		public int PatchSeed { get; init; }
		public bool BetweenPatches { get; init; }
		public Item[] Items { get; init; }
		public Ground[] Grounds { get; init; }

		/// <summary>Null without all of its models: generating again adds what's missing by kind.</summary>
		public ClutterDefinition Create( Dictionary<string, Model> models )
		{
			if ( !Items.All( x => models.ContainsKey( x.Package ) ) ) return null;

			return new()
			{
				EmbeddedResource = new() { ResourceCompiler = "embed" },
				TileSizeEnum = TileSize,
				TileRadius = TileRadius,
				Entries = [.. Items.Select( x => new ClutterEntry { Model = models[x.Package], Weight = x.Weight, LocalScale = x.Size, CastShadows = x.Shadows, EnablePhysics = x.Solid } )],
				Scatterer = new TerrainMaterialScatterer
				{
					Density = Density,
					Scale = new( MinScale, MaxScale ),
					HeightOffset = Height,
					AlignToNormal = OnSlopes,
					ParentTerrainOnly = true,
					Coverage = Coverage,
					PatchSize = PatchSize,
					PatchSeed = PatchSeed,
					BetweenPatches = BetweenPatches,
					UseFallback = false,
					Mappings = [.. Grounds.Select( ground => new TerrainMaterialMapping
					{
						Material = TerrainPresetMaterials.Find( ground.Material ),
						Density = ground.Density,
						EntryIndices = [.. Enumerable.Range( 0, Items.Length ).Where( x => ground.Only.Length == 0 || ground.Only.Contains( Items[x].Package ) )],
					} )],
				},
			};
		}
	}

	/// <summary>On what a preset gave a terrain, which another can replace. Clutter without it is left alone.</summary>
	const string Tag = "terrain_preset";

	// The oaks, bushes and undergrowth share their patches, which make the woods. The grass keeps out of them.
	const float WoodSize = 9000;
	const int WoodSeed = 1;

	static readonly Kind Grass = new( "Grass", ClutterDefinition.TileSizeOption.Size512, 5, 10, 0.45f, 0.85f )
	{
		Height = -1,
		OnSlopes = true,
		Coverage = 0.35f,
		PatchSize = WoodSize,
		PatchSeed = WoodSeed,
		BetweenPatches = true,
		Items = [new( "grass_clump_b", 0.5f ), new( "grassclumpd", 0.45f ), new( "tallgrass_c", 0.02f, 0.6f )],
		Grounds = [new( TerrainPresetMaterials.Grass ), new( TerrainPresetMaterials.DryGrass, 0.2f )],
	};

	static readonly Kind Meadow = new( "Meadow", ClutterDefinition.TileSizeOption.Size1024, 4, 5, 0.6f, 1.1f )
	{
		Height = -1,
		OnSlopes = true,
		Coverage = 0.3f,
		PatchSize = 1600,
		PatchSeed = 3,
		Items = [new( "tallgrass_b", 0.3f, 0.4f ), new( "tallgrass_c", 0.5f, 0.5f ), new( "summer_flowers_01", 0.09f, 0.8f ), new( "summer_flowers_02", 0.11f, 0.8f )],
		Grounds = [new( TerrainPresetMaterials.Grass )],
	};

	static readonly Kind Oaks = new( "Oaks", ClutterDefinition.TileSizeOption.Size4096, 10, 0.1f, 0.7f, 1.05f )
	{
		Height = -4,
		Coverage = 0.35f,
		PatchSize = WoodSize,
		PatchSeed = WoodSeed,
		Items =
		[
			new( "tree_oak_big_a", 0.12f, Shadows: true, Solid: true ),
			new( "tree_oak_big_b", 0.2f, Shadows: true, Solid: true ),
			new( "tree_oak_medium_a", 0.38f, Shadows: true, Solid: true ),
			new( "tree_oak_small_a", 0.3f, Shadows: true, Solid: true ),
		],
		Grounds = [new( TerrainPresetMaterials.Grass ), new( TerrainPresetMaterials.DryGrass, 0.15f, "tree_oak_medium_a", "tree_oak_small_a" )],
	};

	// Some way out of the woods too
	static readonly Kind Bushes = new( "Bushes", ClutterDefinition.TileSizeOption.Size2048, 9, 0.16f, 0.6f, 1.15f )
	{
		Height = -4,
		Coverage = 0.42f,
		PatchSize = WoodSize,
		PatchSeed = WoodSeed,
		Items = [new( "beech_shrub_tall_medium", 0.35f, Shadows: true ), new( "beech_shrub_wide_medium", 0.25f, Shadows: true ), new( "beech_bush_small", 0.4f, Shadows: true )],
		Grounds = [new( TerrainPresetMaterials.Grass ), new( TerrainPresetMaterials.DryGrass, 0.15f )],
	};

	static readonly Kind Undergrowth = new( "Undergrowth", ClutterDefinition.TileSizeOption.Size512, 6, 8, 0.7f, 1.2f )
	{
		Height = 0.5f,
		OnSlopes = true,
		Coverage = 0.35f,
		PatchSize = WoodSize,
		PatchSeed = WoodSeed,
		Items =
		[
			new( "nettle_plant_large", 0.05f ), new( "nettle_plant", 0.09f, 1.2f ), new( "ground_weed", 0.1f, 1.1f ),
			new( "leaves_pile_a2", 0.36f, 0.9f ), new( "leaves_pile_a5", 0.28f, 0.9f ),
			new( "grass_clump_b", 0.2f, 0.65f ), new( "grassclumpd", 0.22f, 0.65f ),
		],
		Grounds = [new( TerrainPresetMaterials.Grass, 0.9f )],
	};

	static readonly Kind Pines = new( "Pines", ClutterDefinition.TileSizeOption.Size2048, 10, 0.3f, 0.8f, 1.7f )
	{
		Height = -3,
		Coverage = 0.4f,
		PatchSize = 5000,
		PatchSeed = 2,
		Items = [new( "pine_shrub_tall_b", 0.5f, Shadows: true, Solid: true ), new( "pine_shrub_wide", 0.35f, Shadows: true ), new( "pine_bush_low_a", 0.25f, Shadows: true )],
		Grounds = [new( TerrainPresetMaterials.Grass, 0.35f ), new( TerrainPresetMaterials.DryGrass ), new( TerrainPresetMaterials.Gravel, 0.1f, "pine_shrub_wide", "pine_bush_low_a" )],
	};

	static readonly Kind Scrub = new( "Scrub", ClutterDefinition.TileSizeOption.Size2048, 9, 0.1f, 0.5f, 1.1f )
	{
		Height = -3,
		Coverage = 0.4f,
		PatchSize = 5000,
		PatchSeed = 4,
		Items = [new( "pine_bush_low_a", 0.75f, Shadows: true ), new( "pine_shrub_wide", 0.25f, 0.8f, Shadows: true )],
		Grounds = [new( TerrainPresetMaterials.Desert ), new( TerrainPresetMaterials.Sand, 0.4f )],
	};

	static readonly Kind Stones = new( "Stones", ClutterDefinition.TileSizeOption.Size1024, 5, 0.6f, 0.7f, 2f )
	{
		OnSlopes = true,
		Items = [new( "rock_scatter_01", 0.35f ), new( "rock_scatter_02", 0.35f ), new( "rock_scatter_03", 0.3f )],
		Grounds =
		[
			new( TerrainPresetMaterials.Gravel ), new( TerrainPresetMaterials.Cliff, 0.5f ),
			new( TerrainPresetMaterials.Dirt, 0.5f ), new( TerrainPresetMaterials.DryGrass, 0.15f ),
		],
	};

	static Kind[] Kinds( TerrainPreset preset ) => preset switch
	{
		TerrainPreset.Hills or TerrainPreset.Island => [Grass, Meadow, Oaks, Bushes, Undergrowth, Stones],
		TerrainPreset.Mountains => [Grass, Oaks, Bushes, Undergrowth, Pines, Stones],
		TerrainPreset.Canyons or TerrainPreset.Dunes => [Scrub],
		_ => [],
	};

	/// <summary>
	/// A preset's clutter by the names of its kinds, installing the models the project doesn't have yet. It only grows on the
	/// materials in <see cref="TerrainPresetMaterials"/>. A kind is null if some of its models can't be had, like when there's no connection.
	/// </summary>
	public static async Task<Dictionary<string, ClutterDefinition>> Install( TerrainPreset preset, Action<float> progress, CancellationToken token )
	{
		var kinds = Kinds( preset );
		var models = new Dictionary<string, Model>();
		string[] packages = [.. kinds.SelectMany( x => x.Items ).Select( x => x.Package ).Distinct()];
		var missing = new List<string>();
		for ( int i = 0; i < packages.Length; i++ )
		{
			var name = packages[i];
			try
			{
				if ( await Install( $"facepunch.{name}", x => progress( (i + x) / packages.Length ), token ) is { IsError: false } model ) models[name] = model;
				else missing.Add( name );
			}
			catch ( Exception e ) when ( !token.IsCancellationRequested )
			{
				Log.Warning( e, $"Couldn't install facepunch.{name}" );
				missing.Add( name );
			}

			token.ThrowIfCancellationRequested();
			progress( (i + 1f) / packages.Length );
		}

		var clutter = kinds.ToDictionary( x => x.Name, x => x.Create( models ) );
		if ( missing.Count > 0 ) Log.Warning( $"Couldn't download {string.Join( ", ", missing )} from sbox.game, so there's no new {string.Join( ", ", clutter.Where( x => x.Value is null ).Select( x => x.Key ) )} on the terrain. Generate it again to add what's missing." );

		return clutter;
	}

	static async Task<Model> Install( string ident, Action<float> progress, CancellationToken token )
	{
		// What's installed doesn't need a connection
		var package = AssetSystem.GetInstalledPackages().FirstOrDefault( x => x.FullIdent.Equals( ident, StringComparison.OrdinalIgnoreCase ) ) ?? await Package.FetchAsync( ident, false );
		var asset = await AssetSystem.InstallAsync( package, true, progress, token );
		return asset is null ? null : await Model.LoadAsync( asset.Path );
	}

	/// <summary>
	/// Give a terrain this clutter in place of what other presets gave it. Leaves the kinds it has as they are, also those that are
	/// null here, along with any other clutter and children that have more on them.
	/// </summary>
	public static Change Set( Terrain terrain, Dictionary<string, ClutterDefinition> clutter )
	{
		var names = Enum.GetValues<TerrainPreset>().SelectMany( Kinds ).Select( x => x.Name ).ToHashSet();
		var has = terrain.GameObject.Children.Where( x => names.Contains( x.Name ) && x.Tags.Has( Tag, false ) && x.Children.Count == 0 && x.Components.Count == 1 &&
			x.Components.Get<ClutterComponent>( FindMode.EverythingInSelf ) is { Infinite: true, Clutter.EmbeddedResource: not null } ).ToArray();

		var removed = has.Where( x => !clutter.ContainsKey( x.Name ) ).ToArray();
		var was = Save( removed );
		var added = new List<GameObject>();
		using ( terrain.Scene.Push() )
		{
			foreach ( var (name, definition) in clutter.Where( x => x.Value is not null && !has.Any( child => child.Name == x.Key ) ) )
			{
				// A tag that the terrain has too can only be given to it before it's a child
				var child = new GameObject( true, name );
				child.Tags.Add( Tag );
				child.SetParent( terrain.GameObject, false );
				var component = child.Components.Create<ClutterComponent>();
				component.Mode = ClutterComponent.ClutterMode.Infinite;
				component.Clutter = definition;
				added.Add( child );
			}
		}

		var change = new Change( was, Save( added ) );
		foreach ( var child in removed ) Remove( child );
		return change;
	}

	static Saved[] Save( IEnumerable<GameObject> children ) => [.. children.Select( x => new Saved( x.Id, x.Serialize(), x.GetNextSibling( false )?.Id ) )];

	static void Remove( GameObject child )
	{
		SceneEditorSession.Resolve( child.Scene )?.Selection.Remove( child );
		// Undo and redo can both run before the end of the frame, and an id can only be on one object
		child.DestroyImmediate();
	}

	/// <summary>A child of a terrain, and the one after it.</summary>
	public sealed record Saved( Guid Id, JsonObject Json, Guid? Next );

	/// <summary>The children that a terrain lost and gained.</summary>
	public sealed record Change( Saved[] Removed, Saved[] Added )
	{
		public void Undo( Terrain terrain ) => Swap( terrain, Added, Removed );
		public void Redo( Terrain terrain ) => Swap( terrain, Removed, Added );

		static void Swap( Terrain terrain, Saved[] from, Saved[] to )
		{
			using var scope = terrain.Scene.Push();

			foreach ( var saved in from )
			{
				if ( terrain.Scene.Directory.FindByGuid( saved.Id ) is { IsValid: true } child ) Remove( child );
			}

			// The last one first, so the one after each is there to put it before
			foreach ( var saved in to.Reverse() )
			{
				var child = new GameObject( terrain.GameObject );
				child.Deserialize( saved.Json );
				if ( saved.Next is { } id && terrain.Scene.Directory.FindByGuid( id ) is { IsValid: true } next && next.Parent == terrain.GameObject ) next.AddSibling( child, true, false );
			}
		}
	}
}
