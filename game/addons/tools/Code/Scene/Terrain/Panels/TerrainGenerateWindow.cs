using System.Threading;
using Sandbox.Clutter;
using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;
using PanelSheet = Sandbox.UI.ControlSheet;
using Tasks = System.Threading.Tasks.Task;

namespace Editor.TerrainEditor;

/// <summary>Replaces a terrain's ground with some from a preset.</summary>
sealed class TerrainGenerateWindow : TerrainWindow
{
	sealed class Settings
	{
		/// <summary>How many regions wide and long the terrain will be.</summary>
		[Property, Range( 1, TerrainStorage.MaxRegionsPerSide ), Step( 1 ), HideIf( nameof( KeepRegions ), true )] public int RegionsAcross { get; set; } = 4;

		/// <summary>Only make ground in the regions the terrain has.</summary>
		[Property, Title( "Keep Its Regions" )] public bool KeepRegions { get; set; }

		/// <summary>Each number makes other ground.</summary>
		[Property] public int Seed { get; set; } = 1;

		/// <summary>How big its features are. A bigger terrain has bigger ones to begin with.</summary>
		[Property, Range( 0.25f, 4 )] public float Scale { get; set; } = 1;

		/// <summary>How tall its features are.</summary>
		[Property, Range( 0.25f, 2 )] public float Height { get; set; } = 1;

		/// <summary>Paint it with materials that suit the preset, in place of the ones the terrain has.</summary>
		[Property] public bool PresetMaterials { get; set; } = true;

		/// <summary>
		/// Scatter grass, stones and trees that suit the preset round the camera, in place of another preset's. Each kind is a
		/// child of the terrain, with a Clutter Renderer to change it in. Their models are downloaded from sbox.game.
		/// </summary>
		[Property, Title( "Plants And Stones" ), HideIf( nameof( PresetMaterials ), false )] public bool Clutter { get; set; } = true;
	}

	/// <summary>Materials to paint with, what they look like from far away, and which of them goes where, by index or -1.</summary>
	sealed record Paint( TerrainMaterial[] Materials, Color[] Colors, int[] Parts );

	const int PictureSize = 256, ThumbSize = 64;

	// For a terrain without a size
	const float UsualUnitsPerTexel = 40;

	// In the order of TerrainGenerator.Paint
	static readonly string[] Parts = ["Ground", "Steep", "Low", "High", "Dry", "Loose"];

	readonly Settings _settings = new() { Seed = NewSeed() };
	readonly Panel _picture;
	readonly Dictionary<TerrainPreset, Panel> _presets = new();
	readonly CancellationTokenSource _closed = new();

	// The terrain's own materials, painted as they're picked below, and each preset's
	Paint _own;
	readonly Dictionary<TerrainPreset, Paint> _paints = Enum.GetValues<TerrainPreset>().ToDictionary( x => x, PresetPaint );
	readonly Panel _side;
	Panel _picker;

	TerrainPreset _preset;
	TerrainGenerator _shown;
	bool _shownPreset;
	bool _drawing, _generating;
	volatile float _progress;
	float _installed;

	public static void Open( Terrain terrain ) => _ = new TerrainGenerateWindow( NewWindow( "Generate Terrain" ), terrain );

	TerrainGenerateWindow( PanelWindow window, Terrain terrain ) : base( window, terrain, "Generate" )
	{
		AddClass( "generate" );
		var regions = terrain.Storage.Regions;
		_settings.KeepRegions = !TerrainDetail.IsSquare( terrain.Storage );
		if ( !_settings.KeepRegions && regions.Count > 1 ) _settings.RegionsAcross = (int)MathF.Sqrt( regions.Count );

		var left = Body.Add.Panel( "left" );
		_picture = left.Add.Panel( "preview" );
		left.AddChild( new PanelButton( "Another Seed", "casino", "flatbutton", () => _settings.Seed = NewSeed() ) );

		_side = Body.Add.Panel( "side" );
		var presets = _side.Add.Panel( "presets" );
		foreach ( var preset in Enum.GetValues<TerrainPreset>() )
		{
			var cell = presets.Add.Panel( "cell" );
			cell.Add.Panel( "thumb" );
			cell.Add.Label( $"{preset}", "name" );
			cell.AddEventListener( "onclick", () => _preset = preset );
			_presets[preset] = cell;
		}

		_side.AddChild<PanelSheet>().Target = _settings.GetSerialized().ToList();
		_settings.PresetMaterials = TerrainPresetMaterials.AreAll( terrain.Storage.Materials );
		ShowOwnMaterials();
	}

	// Pick which of the terrain's materials goes where. It can get others while this is open
	void ShowOwnMaterials()
	{
		var materials = Terrain.Storage.Materials;
		if ( _own is not null && _own.Materials.SequenceEqual( materials ) ) return;

		_picker?.Delete( true );
		_shown = null;
		_own = new( [.. materials], [.. materials.Select( Average )], new int[Parts.Length] );
		if ( materials.Count == 0 )
		{
			_picker = _side.Add.Label( "The terrain has no materials of its own.", "found" );
			return;
		}

		_picker = _side.Add.Panel( "channels" );
		for ( int i = 0; i < Parts.Length; i++ )
		{
			int part = i;
			_own.Parts[i] = i < materials.Count ? i : -1;

			var field = _picker.Add.Panel( "channel" );
			field.Add.Label( Parts[i] );
			var options = materials.Take( TerrainMaps.MaxMaterials ).Select( ( x, index ) => new Sandbox.UI.Option( ShortName( x ), $"{index}" ) );
			field.AddChild( new DropDown
			{
				Options = [.. i == 0 ? [] : new[] { new Sandbox.UI.Option( "None", "-1" ) }, .. options],
				Value = $"{_own.Parts[i]}",
				ValueChanged = value => _own.Parts[part] = int.Parse( value ),
			} );
		}
	}

	public override void OnDeleted()
	{
		_closed.Cancel();
		base.OnDeleted();
	}

	static int NewSeed() => Game.Random.Int( 1, 9999 );

	// There's no room for what most of them begin with
	static string ShortName( TerrainMaterial material )
	{
		var name = material?.ResourceName ?? "missing";
		return name.StartsWith( "terrain_" ) ? name["terrain_".Length..] : name;
	}

	/// <summary>The color a material is from far away.</summary>
	static Color Average( TerrainMaterial material )
	{
		var texture = material?.BCRTexture;
		if ( texture is null || !texture.IsValid() ) return new Color( 0.6f );

		return texture.GetPixels( texture.Mips - 1 )[0];
	}

	static Paint PresetPaint( TerrainPreset preset )
	{
		var parts = TerrainPresetMaterials.For( preset );
		TerrainMaterial[] materials = [.. parts.Where( x => x is not null ).Distinct()];
		return new( materials, [.. materials.Select( Average )], [.. parts.Select( x => Array.IndexOf( materials, x ) )] );
	}

	Paint PaintFor( TerrainPreset preset ) => _settings.PresetMaterials ? _paints[preset] : _own;

	TerrainGenerator Generator( TerrainPreset preset )
	{
		var storage = Terrain.Storage;
		var parts = PaintFor( preset ).Parts;
		return new()
		{
			Preset = preset,
			Seed = _settings.Seed,
			Scale = _settings.Scale,
			Tallness = _settings.Height,
			Regions = _settings.KeepRegions ? [.. storage.Regions] : TerrainGenerator.Square( _settings.RegionsAcross ),
			UnitsPerTexel = storage.TerrainSize > 0 ? storage.TerrainSize / storage.Resolution : UsualUnitsPerTexel,
			Materials = new( parts[0], parts[1], parts[2], parts[3], parts[4], parts[5] ),
		};
	}

	static bool Same( TerrainGenerator a, TerrainGenerator b ) => a is not null && a.Regions.SequenceEqual( b.Regions ) && a with { Regions = b.Regions } == b;

	public override void Tick()
	{
		base.Tick();
		if ( !Terrain.IsValid() || Terrain.Storage is null ) return;

		if ( _generating )
		{
			SetStatus( _progress < 1 ? $"Generating… {_progress * 100:0}%" : $"Downloading plants and stones… {_installed * 100:0}%", false );
			return;
		}

		foreach ( var (preset, cell) in _presets ) cell.SetClass( "selected", preset == _preset );

		ShowOwnMaterials();
		_picker.SetClass( "hidden", _settings.PresetMaterials );

		var generator = Generator( _preset );
		if ( !_drawing && !(Same( _shown, generator ) && _shownPreset == _settings.PresetMaterials) ) _ = DrawPictures( generator );

		SetStatus( $"{generator.Size:n0} units across, {generator.Relief:n0} high. Replaces the ground{(_settings.PresetMaterials ? " and materials" : "")}.", true );
	}

	// One at a time. If the settings have moved on by the end of it, the next frame draws them
	async Task DrawPictures( TerrainGenerator generator )
	{
		_drawing = true;
		// They don't change with the preset that's picked, which brings its own materials
		var picked = _shown is null ? null : _shown with { Preset = generator.Preset, Materials = _settings.PresetMaterials ? generator.Materials : _shown.Materials };
		var thumbs = !Same( picked, generator ) || _shownPreset != _settings.PresetMaterials;
		(_shown, _shownPreset) = (generator, _settings.PresetMaterials);

		var presets = thumbs ? _presets.Keys.ToArray() : [];
		var each = presets.Select( x => (Generator: Generator( x ), PaintFor( x ).Colors) ).ToArray();
		var colors = PaintFor( generator.Preset ).Colors;
		byte[] picture;
		byte[][] small;
		try
		{
			(picture, small) = await Tasks.Run( () => (generator.Picture( PictureSize, colors ), each.Select( x => x.Generator.Picture( ThumbSize, x.Colors ) ).ToArray()) );
		}
		finally
		{
			_drawing = false;
		}

		if ( !IsValid ) return;

		_picture.Style.BackgroundImage = Texture.Create( PictureSize, PictureSize ).WithData( picture ).Finish();
		foreach ( var (preset, pixels) in presets.Zip( small ) )
			_presets[preset].Children.First().Style.BackgroundImage = Texture.Create( ThumbSize, ThumbSize ).WithData( pixels ).Finish();
	}

	// The settings that generating replaces
	static (float Size, float Height, bool HeightBlend) Replaced( TerrainStorage storage ) => (storage.TerrainSize, storage.TerrainHeight, storage.MaterialSettings.HeightBlendEnabled);

	protected override async Task<bool> Apply()
	{
		var storage = Terrain.Storage;
		var (before, materialsBefore, settingsBefore) = (new TerrainSnapshot( storage ), storage.Materials.ToArray(), Replaced( storage ));
		var generator = Generator( _preset );
		var materials = PaintFor( _preset ).Materials;
		(_generating, _progress, _installed) = (true, 0, 0);
		SetStatus( "Generating…", false );
		TerrainGenerator.Ground ground;
		Dictionary<string, ClutterDefinition> clutter = null;
		try
		{
			var generating = Tasks.Run( () => generator.Generate( x => _progress = x, _closed.Token ) );
			// It only grows on the preset's materials
			if ( _settings.PresetMaterials ) clutter = _settings.Clutter ? await TerrainPresetClutter.Install( generator.Preset, x => _installed = x, _closed.Token ) : [];
			ground = await generating;
		}
		catch ( OperationCanceledException )
		{
			return false;
		}
		finally
		{
			_generating = false;
		}

		if ( !IsValid || !Terrain.IsValid() ) return false;

		// All of it is replaced, along with what's been done since, and a stroke that hasn't finished would go on from this
		if ( Terrain.Storage != storage || Replaced( storage ) != settingsBefore || !storage.Materials.SequenceEqual( materialsBefore )
			|| TerrainMaps.IsBeingEdited( Terrain ) || new TerrainSnapshot( storage ).Changed( before ) is not { Width: 0 } )
		{
			Log.Warning( $"{Terrain.GameObject.Name} has changed since it started generating, so it's been left as it is. Generate it again to replace it." );
			return false;
		}

		return TerrainUndo.Change( Terrain, "Generate Terrain", Terrain.SyncFlags.Height | Terrain.SyncFlags.Control, x =>
		{
			ground.ApplyTo( x );
			x.Materials.Clear();
			x.Materials.AddRange( materials );
		}, clutter, replaces: true );
	}
}
