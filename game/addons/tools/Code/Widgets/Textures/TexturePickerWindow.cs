using Sandbox.Resources;
using Sandbox.UI.Construct;
using System.Diagnostics;
using System.IO;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;

namespace Editor;

/// <summary>
/// Previews texture edits on the inspected property until the user accepts or cancels.
/// </summary>
internal sealed class TexturePickerWindow : Panel
{
	readonly IValid owner;
	readonly SerializedProperty property;
	readonly PanelWindow window;
	readonly Action restoreOriginalValues;
	readonly int openingRevision;
	readonly FileBrowser browser;
	readonly FileSystemBrowserSource assets = new( FileSystem.Content, "Assets" );
	TextureFolderSource folders;
	bool refreshFolders;
	readonly EverythingLocation renderTextures = new() { AssetTypeFilter = AssetType.FromType( typeof( RenderTextureAsset ) ) };
	readonly Panel previewStage;
	readonly Panel dockedPreview;
	readonly PanelLabel filePrompt;
	readonly TexturePreview preview;
	readonly Panel properties;
	readonly PanelLabel status;
	readonly PanelButton apply;
	readonly Dictionary<PanelButton, TypeDescription> sources = new();
	readonly Dictionary<TypeDescription, ResourceGenerator<Texture>> drafts = new();
	readonly HashSet<string> imageExtensions = new( AssetType.ImageFile.FileExtensions, StringComparer.OrdinalIgnoreCase );

	TypeDescription source;
	ResourceGenerator<Texture> draft;
	string diskFolder;
	int revision;
	int selectionRevision;
	bool pending;
	bool generating;
	bool applyWhenReady;
	bool hasLivePreview;
	readonly Stopwatch previewTimer = new();
	double previewIntervalSeconds;

	internal static void Open( IValid owner, SerializedProperty property )
	{
		if ( !property.IsValid || !property.IsEditable || owner is Widget { ReadOnly: true } ) return;

		var existing = PanelWindow.All.SelectMany( w => w.Root.Children ).OfType<TexturePickerWindow>().FirstOrDefault( p => p.owner == owner );
		if ( existing is not null )
		{
			existing.window.Focus();
			return;
		}

		using var icon = new Bitmap( 64, 64 );
		icon.DrawText( new TextRendering.Scope( "texture", Theme.Blue, 48, "Material Symbols Outlined" ), new Rect( 8, 0, 56, 64 ), TextFlag.LeftCenter );

		PanelWindow window = null;
		try
		{
			window = new PanelWindow( $"Texture Picker ({property.DisplayName})", new Vector2( 1280, 740 ) );
			window.MinSize = new( 920, 520 );
			if ( owner is Widget widget && widget.GetAncestor<StickyPopup>() is { } popup )
			{
				window.KeepOnTop = true;
				popup.AddChildWindow( window );
			}

			window.SetIcon( icon );
			window.Root.AddChild( new TexturePickerWindow( window, owner, property ) );
			window.MoveToCenter();
			window.Focus();

			// The picker now keeps the window until it closes.
			window = null;
		}
		finally
		{
			window?.Dispose();
		}
	}

	TexturePickerWindow( PanelWindow window, IValid owner, SerializedProperty property )
	{
		this.window = window;
		this.property = property;
		this.owner = owner;
		restoreOriginalValues = AssetPickerEdit.CaptureOriginalValues<Texture>( property );
		StyleSheet.Load( "/styles/texturepicker.scss" );
		AddClass( "editor-window texture-picker" );

		var body = Add.Panel( "picker-body" );
		var palette = body.Add.Panel( "sidebar source-palette" );
		var files = palette.Add.Panel( "source-group" );
		files.Add.Label( "ASSETS", "source-heading" );
		var generators = palette.Add.Panel( "source-group" );
		generators.Add.Label( "GENERATORS", "source-heading" );
		foreach ( var type in EditorTypeLibrary.GetGenericTypes( typeof( ResourceGenerator<> ), [typeof( Texture )] ).Where( t => !t.TargetType.IsAbstract ).OrderBy( t => t.Order ).ThenBy( t => t.Title ) )
		{
			var icon = type.TargetType == typeof( ImageFileGenerator ) ? "folder" : type.Icon;
			var group = IsFileSource( type ) ? files : generators;
			var button = group.AddChild( new PanelButton( GetSourceTitle( type ), icon, "navitem", () => SelectSource( type ) ) );
			sources.Add( button, type );
		}

		browser = body.AddChild<FileBrowser>();
		browser.Tree.GetFolderIcon = GetFolderIcon;
		browser.Grid.GetThumbnail = path => AssetSystem.FindByPath( path ) is null ? null : Texture.Load( $"thumb:{path}" );
		browser.OnFilePicked = SelectFile;
		browser.Grid.OnFileActivated = ActivateFile;
		browser.Grid.GetDetails = assets.GetDetails;

		previewStage = body.Add.Panel( "preview-stage-area" );
		previewStage.Add.Label( "Preview", "heading" );
		var inspector = body.Add.Panel( "image-inspector" );
		dockedPreview = inspector.Add.Panel( "docked-preview" );
		dockedPreview.Add.Label( "Preview", "heading" );
		var empty = dockedPreview.Add.Panel( "empty" );
		empty.Add.Icon( "image", "icon" );
		filePrompt = empty.Add.Label( "", "hint" );
		preview = new TexturePreview { DisplayName = null };
		properties = inspector.Add.Panel( "source-properties" );

		var footer = Add.Panel( "picker-footer" );
		status = footer.Add.Label( "", "selection" );
		footer.AddChild( new PanelButton( "Cancel", window.Dispose ) );
		apply = footer.AddChild( new PanelButton( "Apply", null, "primarybutton", Apply ) );

		var current = property.GetValue<Texture>();
		var generator = current?.EmbeddedResource is { } embedded ? ResourceGenerator.Create<Texture>( embedded ) : null;
		generator ??= new ImageFileGenerator { FilePath = current?.ResourcePath };
		if ( generator is ImageFileGenerator image && image.FilePath?.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) == true )
			image.FilePath = image.FilePath[..^2];

		var initial = EditorTypeLibrary.GetType( generator.GetType() );
		drafts[initial] = generator;
		var start = (generator as ImageFileGenerator)?.FilePath;
		if ( string.IsNullOrEmpty( start ) && property.TryGetAttribute<AssetHintAttribute>( out var hint ) )
			start = hint.Pattern;

		var folder = Path.GetDirectoryName( start )?.Replace( '\\', '/' );
		if ( !string.IsNullOrEmpty( folder ) && FileSystem.Content.DirectoryExists( folder ) )
			diskFolder = folder;

		SelectSource( initial );
		openingRevision = revision;
		EditorEvent.Register( this );
	}

	[Event( "content.changed" )]
	void OnContentChanged( string path )
	{
		if ( BrowsesFiles && (IncludeFile( path ) || !Path.HasExtension( path )) ) refreshFolders = true;
	}

	/// <summary>
	/// Restores unconfirmed previews on every close path.
	/// </summary>
	public override void OnDeleted()
	{
		EditorEvent.Unregister( this );
		try
		{
			if ( hasLivePreview ) restoreOriginalValues();
		}
		finally
		{
			base.OnDeleted();
		}
	}

	static (string Icon, Color? Tint) GetFolderIcon( IFileBrowserSource source, string folder )
	{
		if ( source is EverythingLocation ) return ("public", Theme.Yellow);
		if ( folder.Length == 0 ) return ("folder_special", Theme.Yellow);

		var metadataPath = FileSystem.Content.GetFullPath( $"{folder}/{FolderMetadata.FileName}" );
		if ( string.IsNullOrEmpty( metadataPath ) ) return ("folder", Theme.Yellow);

		var metadata = FolderMetadata.Load( Path.GetDirectoryName( metadataPath ) );
		return (string.IsNullOrEmpty( metadata.Icon ) ? "folder" : metadata.Icon, metadata.Color);
	}

	static string GetSourceTitle( TypeDescription type ) => type.TargetType switch
	{
		var t when t == typeof( ImageFileGenerator ) => "From Disk",
		var t when t == typeof( RenderTextureAssetGenerator ) => "Render Texture",
		var t when t == typeof( LinearGradient ) => "Linear Gradient",
		var t when t == typeof( RadialGradient ) => "Radial Gradient",
		var t when t == typeof( RandomTextureGenerator ) => "Noise",
		var t when t == typeof( SvgSourceGenerator ) => "SVG Source",
		_ => type.Title
	};

	static bool IsFileSource( TypeDescription type ) => type.TargetType.IsAssignableTo( typeof( ImageFileGenerator ) ) || type.TargetType.IsAssignableTo( typeof( RenderTextureAssetGenerator ) );

	bool BrowsesFiles => IsFileSource( source );

	bool IsTextureAsset => draft is ImageFileGenerator image && image.FilePath?.EndsWith( ".vtex", StringComparison.OrdinalIgnoreCase ) == true;

	string FilePath => draft switch
	{
		ImageFileGenerator image => image.FilePath,
		RenderTextureAssetGenerator render => render.Asset?.ResourcePath,
		_ => null
	};

	bool IncludeFile( string path )
	{
		var extension = Path.GetExtension( path );
		if ( draft is RenderTextureAssetGenerator ) return extension.Equals( ".rtex", StringComparison.OrdinalIgnoreCase );
		if ( extension.Equals( ".vtex", StringComparison.OrdinalIgnoreCase ) )
			return !path.EndsWith( ".generated.vtex", StringComparison.OrdinalIgnoreCase );

		return draft is ImageFileGenerator && !path.EndsWith( "_c.t.png", StringComparison.OrdinalIgnoreCase ) && imageExtensions.Contains( extension.TrimStart( '.' ) );
	}

	void SelectSource( TypeDescription type )
	{
		if ( source == type ) return;
		if ( draft is ImageFileGenerator ) diskFolder = browser.Navigation.Folder;
		source = type;
		if ( !drafts.TryGetValue( type, out draft ) )
			drafts[type] = draft = type.Create<ResourceGenerator<Texture>>();

		foreach ( var (button, id) in sources ) button.Active = id == type;

		browser.Style.Display = BrowsesFiles ? DisplayMode.Flex : DisplayMode.None;
		dockedPreview.Style.Display = browser.Style.Display;
		previewStage.Style.Display = BrowsesFiles ? DisplayMode.None : DisplayMode.Flex;
		preview.Parent = BrowsesFiles ? dockedPreview : previewStage;

		if ( BrowsesFiles )
		{
			folders = new TextureFolderSource( assets, IncludeFile );
			refreshFolders = false;
			if ( draft is RenderTextureAssetGenerator )
			{
				browser.SetSources( renderTextures, folders );
			}
			else
			{
				browser.Source = folders;
				browser.Navigation.Navigate( folders.NearestFolder( diskFolder ) );
			}
			browser.Grid.SelectedFile = FilePath;
		}

		properties.DeleteChildren( true );
		if ( draft is not RenderTextureAssetGenerator )
		{
			var serialized = draft.GetSerialized();
			serialized.OnPropertyChanged = _ => QueuePreview();
			properties.Add.Label( "Properties", "heading" );
			if ( draft is ColorTextureGenerator )
			{
				properties.AddChild( new ColorPickerControl { Property = serialized.GetProperty( nameof( ColorTextureGenerator.Color ) ) } );
			}
			else
			{
				properties.AddChild( new Sandbox.UI.ControlSheet
				{
					Target = serialized.ToList(),
					PropertyFilter = p => draft is not ImageFileGenerator || p.Name != nameof( ImageFileGenerator.FilePath )
				} );
			}
		}

		QueuePreview( selectionChanged: true );
	}

	void SelectFile( string path )
	{
		var changed = !string.Equals( path, FilePath, StringComparison.OrdinalIgnoreCase );
		switch ( draft )
		{
			case ImageFileGenerator image:
				image.FilePath = path;
				break;
			case RenderTextureAssetGenerator render:
				render.Asset = AssetSystem.FindByPath( path )?.LoadResource<RenderTextureAsset>();
				break;
			default:
				return;
		}
		QueuePreview( selectionChanged: changed );
	}

	void QueuePreview( bool selectionChanged = false )
	{
		revision++;
		applyWhenReady = false;
		if ( selectionChanged )
		{
			selectionRevision++;
			previewIntervalSeconds = 0;
			preview.Texture = null;
			preview.DisplayName = null;
		}
		pending = !BrowsesFiles || !string.IsNullOrWhiteSpace( FilePath );
		apply.Disabled = true;
		var showProperties = properties.ChildrenCount > 0 && pending && !IsTextureAsset;
		properties.Style.Display = showProperties ? DisplayMode.Flex : DisplayMode.None;
		dockedPreview.SetClass( "full-height", properties.Style.Display == DisplayMode.None );
		dockedPreview.SetClass( "awaiting-file", !pending );
		if ( pending )
		{
			status.Text = "Updating preview…";
		}
		else
		{
			filePrompt.Text = draft is RenderTextureAssetGenerator ? "Select a render texture to preview" : "Select a texture to preview";
			status.Text = "";
		}
	}

	void ActivateFile( string path )
	{
		if ( !string.Equals( path, FilePath, StringComparison.OrdinalIgnoreCase ) || (apply.Disabled && !pending && !generating) )
			SelectFile( path );

		if ( apply.Disabled )
		{
			applyWhenReady = true;
		}
		else
		{
			Apply();
		}
	}

	/// <summary>
	/// Coalesces property edits and closes the window if its inspector goes away.
	/// </summary>
	public override void Tick()
	{
		base.Tick();
		if ( !CanEdit )
		{
			window.Dispose();
			return;
		}
		if ( refreshFolders && BrowsesFiles )
		{
			refreshFolders = false;
			folders.Refresh();
			if ( browser.Source == folders ) browser.Navigation.Navigate( folders.NearestFolder( browser.Navigation.Folder ) );
			browser.Refresh();
		}
		if ( pending && !generating && previewTimer.Elapsed.TotalSeconds >= previewIntervalSeconds ) _ = Generate();
	}

	/// <summary>
	/// Discard the draft when Escape reaches the window.
	/// </summary>
	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.Button == "escape" )
		{
			e.StopPropagation = true;
			window.Dispose();
			return;
		}

		base.OnButtonTyped( e );
	}

	async Task Generate()
	{
		pending = false;
		generating = true;
		var request = revision;
		var selection = selectionRevision;
		previewTimer.Restart();
		try
		{
			Texture result;
			if ( draft is RenderTextureAssetGenerator render )
			{
				// The asset owns this texture. Only attach the property reference when the user applies it.
				result = render.Asset?.Texture;
			}
			else
			{
				// Some generators await work. Capture their settings before the next edit can change them.
				var snapshot = source.Create<ResourceGenerator<Texture>>();
				snapshot.Deserialize( Json.ToNode( draft ).AsObject() );
				result = await snapshot.CreateAsync( ResourceGenerator.Options.Default, default );
			}

			if ( !IsValid || IsDeleting || !CanEdit || selection != selectionRevision ) return;
			if ( !result.IsValid() || result.IsError || result == Texture.Invalid )
				throw new InvalidDataException( "Could not generate a texture from this source." );

			// While dragging, show completed builds but only let the user apply the latest edit.
			preview.Texture = result;
			preview.DisplayName = Path.GetFileName( result.ResourcePath );
			// Opening a mixed selection must leave each object's original texture in place.
			if ( request != openingRevision ) SetLiveTexture( result );
			if ( request != revision ) return;

			apply.Disabled = false;
			status.Text = FilePath ?? GetSourceTitle( source );
			if ( applyWhenReady ) Apply();
		}
		catch ( Exception ex )
		{
			if ( !IsValid || request != revision ) return;
			status.Text = ex.Message;
		}
		finally
		{
			generating = false;
			if ( selection == selectionRevision )
			{
				// Allow one build's worth of idle time, capped so the last edit stays responsive.
				var buildSeconds = previewTimer.Elapsed.TotalSeconds;
				previewIntervalSeconds = Math.Max( 1.0 / 60.0, buildSeconds + Math.Min( buildSeconds, 0.25 ) );
			}
		}
	}

	bool CanEdit => owner.IsValid && owner is not Widget { ReadOnly: true } && property.IsValid && property.IsEditable;

	void SetLiveTexture( Texture texture )
	{
		if ( !property.IsMultipleDifferentValues && ReferenceEquals( property.GetValue<Texture>(), texture ) ) return;

		hasLivePreview = true;
		property.SetValue( texture );
	}

	void Apply()
	{
		if ( apply.Disabled || !CanEdit || !preview.Texture.IsValid() ) return;

		if ( hasLivePreview || revision != openingRevision || property.IsMultipleDifferentValues )
		{
			// Take the undo snapshot from the opening values, then commit within the same frame.
			if ( hasLivePreview ) restoreOriginalValues();
			property.Parent?.NoteStartEdit( property );
			try
			{
				var texture = draft is RenderTextureAssetGenerator render ? render.Create( ResourceGenerator.Options.Default ) : preview.Texture;
				property.SetValue( texture );
				hasLivePreview = false;
			}
			finally
			{
				property.Parent?.NoteFinishEdit( property );
			}
		}
		window.Dispose();
	}
}
