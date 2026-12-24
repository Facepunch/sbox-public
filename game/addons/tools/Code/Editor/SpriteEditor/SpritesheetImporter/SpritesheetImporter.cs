using Sandbox.Resources;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.SpriteEditor;

public sealed partial class Window
{
	internal async void Import( bool sheet )
	{
		if ( Animation == null || pickingFile ) return;
		var animation = Animation;
		pickingFile = true;
		try
		{
			var root = Project.Current.GetAssetsPath();
			var filter = "Images|" + string.Join( ';', AssetType.ImageFile.FileExtensions.Select( x => x.TrimStart( '.' ) ) );
			if ( sheet )
			{
				var file = await Host.PickOpenFile( root, filter );
				if ( !IsValid || animation != Animation || string.IsNullOrEmpty( file ) ) return;
				var path = AssetSystem.FindByPath( file )?.RelativePath;
				var texture = path == null ? null : Texture.LoadFromFileSystem( path, FileSystem.Mounted );
				if ( texture == null || texture.Width == 0 || texture.Height == 0 )
				{
					ShowError( "Choose a sprite sheet in a mounted asset folder." );
					return;
				}
				_ = new SpritesheetImporter( this, path, texture );
			}
			else
			{
				var files = await Host.PickOpenFiles( root, filter );
				if ( !IsValid || animation != Animation || files == null ) return;
				var paths = files.Select( file => AssetSystem.FindByPath( file )?.RelativePath ).ToArray();
				if ( paths.Any( string.IsNullOrEmpty ) ) { ShowError( "Choose images in a mounted asset folder." ); return; }
				Append( paths.Select( path => new ImageFileGenerator { FilePath = path } ) );
			}
		}
		catch ( Exception e ) { ShowError( e.Message ); }
		finally { pickingFile = false; }
	}

	// Keep source references so a reimport picks up edits to the original image.
	internal void Append( IEnumerable<ImageFileGenerator> sources )
	{
		var frames = sources.Select( generator => generator.Create( ResourceGenerator.Options.Default ) )
			.Where( texture => texture != null ).Select( texture => new Sprite.Frame { Texture = texture } ).ToList();
		if ( frames.Count == 0 ) { ShowError( "No frames could be imported." ); return; }
		Append( frames );
	}

	internal void Append( List<Sprite.Frame> frames )
	{
		if ( Animation == null ) return;
		Edit( frames.Count == 1 ? "Add Frame" : "Import Frames", () => Animation.Frames.AddRange( frames ) );
	}
}

/// <summary>Paint cells in playback order. Removing a cell keeps the remaining order intact.</summary>
internal sealed class SpritesheetImporter : AssetCanvas
{
	private const string Cookie = "SpriteEditor.SpritesheetImporterSettings";
	private readonly Window editor;
	private readonly string path;
	private readonly Texture texture;
	private readonly Panel properties;
	private readonly UI.Button import, clear;
	private SpritesheetImportSettings settings;
	private List<Rect> frames;
	private readonly List<int> order = [];
	private int[] indices;
	private bool removing;

	internal SpritesheetImporter( Window editor, string path, Texture texture )
	{
		this.editor = editor;
		this.texture = texture;
		this.path = path;
		var dialog = new AssetDialog( editor, "Import Sprite Sheet" );
		dialog.AddClass( "sheet-modal" );
		properties = dialog.Body.Add.Panel( "asset-properties" );
		dialog.Body.AddChild( this );
		var tools = properties.AddChild<UI.Toolbar>();
		tools.AddButton( "Reset", "restart_alt", () => Bind( new() ) ).Tooltip = "Restore the default grid";
		tools.AddButton( "Select All", "select_all", SelectAllCells );
		clear = tools.AddButton( "Clear", "deselect", ClearSelection );
		properties.Add.Label( "Drag to select frames in order. Right-drag to remove them.", "message" );
		dialog.Choice( "Cancel" );
		import = dialog.Choice( "Import", Import, true );
		Bind( EditorCookie.Get( Cookie, new SpritesheetImportSettings() ) );
		DetectStrip();
	}

	private void Bind( SpritesheetImportSettings value )
	{
		settings = value;
		var serialized = settings.GetSerialized();
		properties.Children.FirstOrDefault( x => x.HasClass( "sheet-settings" ) )?.Delete( true );
		var sheet = properties.Add.Panel( "sheet-settings" );
		PanelAssetEditor.AddProperties( sheet, serialized );
		serialized.OnPropertyChanged += _ => RebuildGrid();
		settings.OnFrameCountChanged = ClearSelection;
		RebuildGrid();
		ClearSelection();
	}

	private void DetectStrip()
	{
		var w = texture.Width;
		var h = texture.Height;
		if ( Math.Max( w, h ) < 2 * Math.Min( w, h ) ) return;
		if ( Math.Max( w, h ) % Math.Min( w, h ) == 0 ) settings = new();
		settings.HorizontalFrames = Math.Max( 1, w / h );
		settings.VerticalFrames = Math.Max( 1, h / w );
		Bind( settings );
		SelectAllCells();
	}

	private void RebuildGrid()
	{
		frames = settings.GetFrames( texture.Width, texture.Height );
		if ( indices?.Length == frames.Count ) return;
		indices = new int[frames.Count];
		ClearSelection();
	}

	private void ClearSelection()
	{
		order.Clear();
		if ( indices != null ) Array.Clear( indices );
		UpdateActions();
	}

	private void SelectAllCells()
	{
		ClearSelection();
		for ( int i = 0; i < frames.Count; i++ )
		{
			order.Add( i );
			indices[i] = i + 1;
		}
		UpdateActions();
	}

	private void UpdateActions()
	{
		import.Disabled = clear.Disabled = order.Count == 0;
		import.Text = order.Count > 0 ? $"Import ({order.Count})" : "Import";
	}

	private float Scale => Math.Max( 0, Math.Min( (Size.x - 24) / texture.Width, (Size.y - 24) / texture.Height ) );
	private Rect ImageRect
	{
		get
		{
			var size = new Vector2( texture.Width, texture.Height ) * Scale;
			return new( (Size - size) / 2, size );
		}
	}

	protected override void DrawCanvas( Painter painter )
	{
		var image = ImageRect;
		painter.Texture( texture, image, Color.White, Preview.Filter( editor.Filter ) );
		painter.Clip( image );
		painter.TextStyle = new() { FontSize = 12, Color = Color.White, Alignment = TextFlag.Center };
		for ( int i = 0; i < frames.Count; ++i )
		{
			var frame = frames[i];
			var rect = new Rect( image.Position + frame.Position * Scale, frame.Size * Scale );
			painter.Fill = indices[i] > 0 ? Color.FromBytes( 38, 102, 230 ).WithAlpha( 0.5f ) : Color.Transparent;
			painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.65f ) );
			painter.Rect( rect );
			if ( indices[i] > 0 && rect.Width > 16 && rect.Height > 14 ) painter.Text( indices[i].ToString(), rect );
		}
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( e.Button is not ("mouseleft" or "mouseright") ) return;
		removing = e.Button == "mouseright";
		TrackPointer( e );
		PaintCell();
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( Tracking ) PaintCell();
	}

	protected override void PointerReleased( MousePanelEvent e ) => PaintCell();

	private void PaintCell()
	{
		if ( Scale <= 0 || !ImageRect.IsInside( Pointer ) ) return;
		var pixel = (Pointer - ImageRect.Position) / Scale;
		int cell = frames.FindIndex( rect => rect.IsInside( pixel ) );
		if ( cell < 0 || (indices[cell] > 0) != removing ) return;
		if ( removing )
		{
			int index = indices[cell] - 1;
			order.RemoveAt( index );
			indices[cell] = 0;
			for ( int i = index; i < order.Count; ++i ) indices[order[i]] = i + 1;
		}
		else
		{
			order.Add( cell );
			indices[cell] = order.Count;
		}
		UpdateActions();
	}

	private void Import()
	{
		EditorCookie.Set( Cookie, settings );
		var generators = new List<ImageFileGenerator>();
		foreach ( int cell in order )
		{
			var frame = frames[cell];
			int left = Math.Max( 0, (int)frame.Left );
			int top = Math.Max( 0, (int)frame.Top );
			int right = Math.Min( texture.Width, (int)frame.Right );
			int bottom = Math.Min( texture.Height, (int)frame.Bottom );
			if ( right <= left || bottom <= top ) continue;
			generators.Add( new ImageFileGenerator
			{
				FilePath = path,
				Cropping = new UI.Margin( left, top, texture.Width - right, texture.Height - bottom )
			} );
		}
		editor.Append( generators );
	}
}
