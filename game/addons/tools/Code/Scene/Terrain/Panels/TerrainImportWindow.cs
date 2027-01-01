using System.IO;
using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;
using PanelSheet = Sandbox.UI.ControlSheet;
using Tasks = System.Threading.Tasks.Task;

namespace Editor.TerrainEditor;

/// <summary>Sizes a terrain's maps can be.</summary>
public enum TerrainResolution
{
	[Title( "256 × 256" )] S256 = 256,
	[Title( "512 × 512" )] S512 = 512,
	[Title( "1024 × 1024" )] S1024 = 1024,
	[Title( "2048 × 2048" )] S2048 = 2048,
	[Title( "4096 × 4096" )] S4096 = 4096,
	[Title( "8192 × 8192" )] S8192 = 8192,
}

/// <summary>A window that changes a terrain from files.</summary>
abstract class TerrainImportWindow : TerrainWindow
{
	protected TerrainImportWindow( PanelWindow window, Terrain terrain ) : base( window, terrain, "Import" ) { }

	const string HeightFilter = "Heights|png;tga;jpg;raw;r16;r8;bin|All files|*";
	const string ImageFilter = "Images|png;tga;jpg|All files|*";

	/// <summary>Ask for a file of heights. The sidebar has no window of its own to ask from.</summary>
	public static Task<string> PickHeights( PanelWindow window )
	{
		if ( window is not null ) return window.PickOpenFile( null, HeightFilter );

		var dialog = new FileDialog( null ) { Title = "Import Heights" };
		dialog.SetFindExistingFile();
		dialog.SetModeOpen();
		dialog.SetNameFilter( "Heights (*.png *.tga *.jpg *.raw *.r16 *.r8 *.bin);;All files (*)" );
		return Tasks.FromResult( dialog.Execute() ? dialog.SelectedFile : null );
	}

	public static Task<string[]> PickImages( PanelWindow window )
	{
		if ( window is not null ) return window.PickOpenFiles( null, ImageFilter );

		var dialog = new FileDialog( null ) { Title = "Import Paint" };
		dialog.SetFindExistingFiles();
		dialog.SetModeOpen();
		dialog.SetNameFilter( "Images (*.png *.tga *.jpg)" );
		return Tasks.FromResult( dialog.Execute() ? dialog.SelectedFiles.ToArray() : null );
	}
}

/// <summary>Replaces a terrain's heights from an image or a raw file.</summary>
sealed class TerrainHeightImport : TerrainImportWindow
{
	public enum SampleDepth
	{
		[Title( "8-bit" )] Bits8 = 8,
		[Title( "16-bit" )] Bits16 = 16,
	}

	public enum SampleOrder
	{
		[Title( "Low byte first (Windows)" )] LowFirst,
		[Title( "High byte first (Mac)" )] HighFirst,
	}

	/// <summary>How to read the file. A raw file doesn't say, so it's guessed from its length.</summary>
	sealed class Settings
	{
		/// <summary>How many samples wide the file is.</summary>
		[Property, Title( "File Size" ), Group( "Raw File" )] public int Size { get; set; } = 1024;
		[Property, Title( "Depth" ), Group( "Raw File" )] public SampleDepth Depth { get; set; } = SampleDepth.Bits16;
		[Property, Title( "Byte Order" ), Group( "Raw File" ), ShowIf( nameof( Depth ), SampleDepth.Bits16 )] public SampleOrder Order { get; set; }

		/// <summary>The resolution to give the terrain. The heights, and the paint and holes it has, are resampled to it.</summary>
		[Property, Title( "Terrain Resolution" )] public TerrainResolution Resolution { get; set; } = TerrainResolution.S1024;
	}

	const int PreviewSize = 256;

	readonly Settings _settings = new();
	readonly Panel _preview;
	readonly PanelLabel _name;
	readonly PanelLabel _found;
	readonly PanelSheet _sheet;

	byte[] _file;
	ushort[] _heights;
	int _size;
	int _version;
	(int, SampleDepth, SampleOrder) _read;

	public static void Open( Terrain terrain, string path ) => _ = new TerrainHeightImport( NewWindow( "Import Heights" ), terrain, path );

	TerrainHeightImport( PanelWindow window, Terrain terrain, string path ) : base( window, terrain )
	{
		_preview = Body.Add.Panel( "preview" );
		var side = Body.Add.Panel( "side" );

		var file = side.Add.Panel( "file" );
		_name = file.Add.Label( "", "name" );
		file.AddChild( new PanelButton( "Change", null, "flatbutton", async () =>
		{
			if ( await PickHeights( Window ) is { } picked && IsValid ) await Load( picked );
		} ) );
		_found = side.Add.Label( "", "found" );
		_sheet = side.AddChild<PanelSheet>();

		_ = Load( path );
	}

	async Task Load( string path )
	{
		_version++;
		_file = null;
		_heights = null;
		_name.Text = Path.GetFileName( path );
		_name.Tooltip = path;
		_found.Text = "";
		_preview.Style.BackgroundImage = null;
		SetStatus( "Reading…", false );

		var version = _version;
		byte[] file;
		(ushort[] Heights, int Width, int Height, int Bits) image;
		try
		{
			(file, image) = await Tasks.Run( () =>
			{
				var bytes = File.ReadAllBytes( path );
				var read = TerrainHeightFile.ReadImage( bytes, out var width, out var height, out var bits );
				return (bytes, (read, width, height, bits));
			} );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			if ( version == _version && IsValid ) SetStatus( e.Message, false );
			return;
		}

		if ( version != _version || !IsValid ) return;

		bool raw = image.Heights is null;
		if ( raw )
		{
			_file = file;
			var guessed = TerrainHeightFile.GuessRaw( file.Length, Path.GetExtension( path ), out var size, out var bits );
			if ( guessed )
			{
				_settings.Size = size;
				_settings.Depth = (SampleDepth)bits;
			}

			_found.Text = $"{file.Length:n0} bytes";
		}
		else
		{
			_found.Text = $"{image.Width} × {image.Height}, {image.Bits}-bit";
			if ( image.Bits == 8 ) _found.Text += ". Only 256 heights, so slopes will step.";
		}

		if ( (raw ? _settings.Size : image.Width) is > 0 and var width ) _settings.Resolution = Nearest( width );
		_sheet.Target = _settings.GetSerialized().Where( x => x.Name == nameof( Settings.Resolution ) ? SetsResolution : raw ).ToList();

		if ( raw ) await ReadRaw();
		else if ( image.Width != image.Height ) SetStatus( "Heights have to be square.", false );
		else await Show( image.Heights, image.Width );
	}

	/// <summary>Whether the terrain takes on another resolution. One with gaps, or regions before its object, gets the file over what it has.</summary>
	bool SetsResolution => TerrainDetail.IsSquare( Terrain.Storage );

	/// <summary>The largest resolution a file fills, which keeps its detail without making any up.</summary>
	static TerrainResolution Nearest( int size )
		=> Enum.GetValues<TerrainResolution>().Where( x => (int)x <= size ).DefaultIfEmpty( TerrainResolution.S256 ).Max();

	public override void Tick()
	{
		base.Tick();
		if ( _file is not null && _read != (_settings.Size, _settings.Depth, _settings.Order) ) _ = ReadRaw();
	}

	async Task ReadRaw()
	{
		_read = (_settings.Size, _settings.Depth, _settings.Order);
		_heights = null;
		var version = ++_version;

		var (file, size, bits, order) = (_file, _settings.Size, (int)_settings.Depth, _settings.Order);
		long needed = (long)size * size * (bits / 8);
		if ( size < 2 || needed > file.Length )
		{
			_preview.Style.BackgroundImage = null;
			SetStatus( size < 2 ? "Set the file's size." : $"{size} × {size} at {bits}-bit needs {needed:n0} bytes.", false );
			return;
		}

		var heights = await Tasks.Run( () => TerrainHeightFile.ReadRaw( file, size, bits, order == SampleOrder.HighFirst ) );
		if ( version == _version && IsValid ) await Show( heights, size );
	}

	async Task Show( ushort[] heights, int size )
	{
		var version = _version;
		var (pixels, min, max) = await Tasks.Run( () =>
		{
			ushort low = ushort.MaxValue, high = 0;
			foreach ( var height in heights )
			{
				low = Math.Min( low, height );
				high = Math.Max( high, height );
			}

			// Over the range it has, so a shallow one still shows its shape
			var small = TerrainMaps.ResampleHeights( heights, size, PreviewSize );
			var rgba = new byte[PreviewSize * PreviewSize * 4];
			for ( int i = 0; i < small.Length; i++ )
			{
				var grey = (byte)((small[i] - low) * 255 / Math.Max( 1, high - low ));
				rgba[i * 4] = rgba[i * 4 + 1] = rgba[i * 4 + 2] = grey;
				rgba[i * 4 + 3] = 255;
			}

			return (rgba, low, high);
		} );

		if ( version != _version || !IsValid || !Terrain.IsValid() || Terrain.Storage is null ) return;

		_heights = heights;
		_size = size;
		_preview.Style.BackgroundImage = Texture.Create( PreviewSize, PreviewSize ).WithData( pixels ).Finish();

		var scale = Terrain.Storage.TerrainHeight / ushort.MaxValue;
		SetStatus( $"Heights from {min * scale:n0} to {max * scale:n0}. Paint and holes stay.", true );
	}

	protected override Task<bool> Apply()
	{
		var resolution = SetsResolution ? (int)_settings.Resolution : Terrain.Storage.Resolution;
		var resized = resolution != Terrain.Storage.Resolution;
		var heights = resolution == _size ? _heights : TerrainMaps.ResampleHeights( _heights, _size, resolution );

		return Tasks.FromResult( TerrainUndo.Change( Terrain, "Import Terrain Heights", resized ? Terrain.SyncFlags.Height | Terrain.SyncFlags.Control : Terrain.SyncFlags.Height, storage =>
		{
			uint[] control = null;
			if ( resized )
			{
				control = TerrainMaps.ResampleControl( TerrainMaps.Control( storage ), storage.Resolution, resolution );
				storage.SetResolution( resolution );
			}

			TerrainMaps.Set( storage, heights, control );
		} ) );
	}
}

/// <summary>Paints a terrain from images whose channels are each a material's weight.</summary>
sealed class TerrainPaintImport : TerrainImportWindow
{
	sealed record Image( byte[] Pixels, int Size, int[] Materials, DropDown[] Lists );

	static readonly string[] ChannelNames = ["Red", "Green", "Blue", "Alpha"];

	readonly Panel _rows;
	readonly List<Image> _images = new();

	// What there is to pick from, in the terrain's order
	TerrainMaterial[] _materials = [];

	public static void Open( Terrain terrain, string[] files ) => _ = new TerrainPaintImport( NewWindow( "Import Paint" ), terrain, files );

	TerrainPaintImport( PanelWindow window, Terrain terrain, string[] files ) : base( window, terrain )
	{
		AddClass( "paint" );
		_rows = Body.Add.Panel( "images" );
		var add = Body.AddChild( new PanelButton( "Add Images", "add", "flatbutton add", async () =>
		{
			if ( await PickImages( Window ) is { } picked && IsValid ) AddImages( picked );
		} ) );
		add.Tooltip = "Images past the first carry on from its materials";

		AddImages( files );
	}

	void AddImages( string[] files )
	{
		FollowMaterials();
		foreach ( var file in files.Order() )
		{
			var row = _rows.Add.Panel( "image" );
			var preview = row.Add.Panel( "thumb" );
			var detail = row.Add.Panel( "detail" );
			var name = detail.Add.Label( Path.GetFileName( file ), "name" );
			name.Tooltip = file;

			using var bitmap = EditorUtility.LoadBitmap( file );
			if ( bitmap is null || bitmap.Width != bitmap.Height )
			{
				detail.Add.Label( bitmap is null ? "Couldn't be read" : $"{bitmap.Width} × {bitmap.Height}. Images have to be square.", "problem" );
				continue;
			}

			var size = bitmap.Width;
			var pixels = bitmap.EncodeTo( ImageFormat.RGBA8888 );
			name.Text += $"  {size} × {size}";

			// An image without alpha reads as opaque, which isn't a fourth material everywhere
			var opaque = TerrainMaps.IsOpaque( pixels );
			var small = TerrainMaps.ResampleImage( pixels, size, 64 );
			for ( int i = 3; i < small.Length; i += 4 ) small[i] = 255;
			preview.Style.BackgroundImage = Texture.Create( 64, 64 ).WithData( small ).Finish();

			var first = _images.Count * 4;
			var image = new Image( pixels, size, new int[4], new DropDown[4] );
			_images.Add( image );

			var channels = detail.Add.Panel( "channels" );
			for ( int i = 0; i < 4; i++ )
			{
				int channel = i;
				var material = first + i;
				image.Materials[i] = material < _materials.Length && !(i == 3 && opaque) ? material : -1;

				var field = channels.Add.Panel( "channel" );
				field.Add.Label( ChannelNames[i] );
				image.Lists[i] = field.AddChild( new DropDown
				{
					Options = Options(),
					Value = $"{image.Materials[i]}",
					ValueChanged = value =>
					{
						image.Materials[channel] = int.Parse( value );
						Refresh();
					}
				} );
			}
		}

		Refresh();
	}

	List<Sandbox.UI.Option> Options() => [new( "None", "-1" ), .. _materials.Select( ( x, index ) => new Sandbox.UI.Option( x?.ResourceName ?? "Missing", $"{index}" ) )];

	public override void Tick()
	{
		base.Tick();
		if ( Terrain.IsValid() && Terrain.Storage is not null ) FollowMaterials();
	}

	// The terrain's list can change while this is open. What's picked stays picked, wherever it is now. Returns false if some of it is gone
	bool FollowMaterials()
	{
		var (before, now) = (_materials, Terrain.Storage.Materials.Take( TerrainMaps.MaxMaterials ).ToArray());
		if ( now.SequenceEqual( before ) ) return true;

		// A list that's open has what they were
		Sandbox.UI.Popup.CloseAll();
		_materials = now;
		bool isAll = true;
		foreach ( var image in _images )
		{
			for ( int i = 0; i < 4; i++ )
			{
				int was = image.Materials[i];
				if ( was >= 0 && !(was < now.Length && now[was] == before[was]) ) image.Materials[i] = before[was] is { } material ? Array.IndexOf( now, material ) : -1;

				isAll &= was < 0 || image.Materials[i] >= 0;
				image.Lists[i].Options = Options();
				image.Lists[i].Value = $"{image.Materials[i]}";
			}
		}

		Refresh( isAll );
		return isAll;
	}

	void Refresh( bool isAll = true )
	{
		if ( Terrain.Storage.Materials.Count == 0 ) SetStatus( "Add materials to the terrain first.", false );
		else if ( _images.Count == 0 ) SetStatus( "Add images.", false );
		else if ( _images.All( x => x.Materials.All( m => m < 0 ) ) ) SetStatus( "Pick a material for a channel.", false );
		else SetStatus( isAll ? "Each texel keeps its two heaviest materials. Holes stay." : "A material that was picked is gone, so its channel isn't used.", true );
	}

	protected override Task<bool> Apply()
	{
		if ( !FollowMaterials() ) return Tasks.FromResult( false );

		return Tasks.FromResult( TerrainUndo.Change( Terrain, "Import Terrain Paint", Terrain.SyncFlags.Control, storage =>
		{
			var pixels = _images.Select( x => x.Size == storage.Resolution ? x.Pixels : TerrainMaps.ResampleImage( x.Pixels, x.Size, storage.Resolution ) ).ToArray();
			TerrainMaps.Set( storage, control: TerrainMaps.PaintFromWeights( TerrainMaps.Control( storage ), pixels, _images.Select( x => x.Materials ).ToArray() ) );
		} ) );
	}
}
