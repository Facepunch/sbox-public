using Sandbox.UI;
using Sandbox.UI.Construct;
using System.IO;
using System.Threading;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;
using TextEntry = Sandbox.UI.TextEntry;

namespace Editor;

/// <summary>
/// Publishes an addon or asset folder to Steam Workshop from a single panel-based window.
/// </summary>
public sealed partial class WorkshopPublisher : Panel
{
	readonly PanelWindow window;
	readonly Project project;
	readonly string folder;
	readonly AssetPackKind packKind;
	readonly AssetPackPublisher packPublisher;
	AssetPackContent pack;
	readonly Panel body;
	readonly Panel files;
	readonly PanelButton detailsTab;
	readonly PanelButton filesTab;
	readonly PanelButton asNew;
	readonly Panel notes;
	readonly TextEntry description;
	bool titleEdited;
	bool descriptionEdited;
	readonly CancellationTokenSource lifetime = new();
	readonly DropDown items;
	readonly DropDown visibility;
	readonly TextEntry title;
	readonly TextEntry changes;
	readonly PanelButton icon;
	readonly PanelButton upload;
	readonly PanelButton cancel;
	readonly PanelLabel itemDetails;
	readonly PanelLabel message;
	readonly PanelLabel status;
	readonly PanelProgressBar progress;
	readonly Panel addonTypeRow;
	readonly Panel addonTypeChoices;
	readonly HashSet<string> addonTypes;
	readonly List<(string Type, PanelButton Button)> addonTypeButtons = new();
	Texture preview;
	byte[] thumbnail;
	ulong itemId;
	ProjectPublisher.WorkshopItemInfo itemInfo;
	ProjectPublisher publisher;
	CancellationTokenSource uploadCancellation;
	bool loading = true;
	bool uploading;
	bool published;
	bool visibilityChosen;
	bool closeAfterUpload;
	string error;

	/// <summary>
	/// Opens the addon's publisher, or focuses its existing window.
	/// </summary>
	public static WorkshopPublisher Open( Project project )
	{
		ArgumentNullException.ThrowIfNull( project );
		if ( !ProjectPublisher.PublishesOnlyToWorkshop( project ) )
			throw new ArgumentException( "Workshop Publisher only publishes addons.", nameof( project ) );

		return OpenWindow( project, null );
	}

	[Event( "folder.contextmenu", Priority = 65 )]
	static void OnFolderMenu( FolderContextMenu menu )
	{
		if ( AssetPackContent.CanPublish( Project.Current?.GetAssetsPath(), menu.Target?.FullName, AssetPackKind.AssetPack ) )
			menu.Menu.AddOption( "Publish Asset Pack…", "cloud_upload", () => OpenFolder( menu.Target.FullName, AssetPackKind.AssetPack ) );
		else if ( AssetPackContent.CanPublish( Project.Current?.GetEditorPath(), menu.Target?.FullName, AssetPackKind.EditorPack ) )
			menu.Menu.AddOption( "Publish Editor Pack…", "cloud_upload", () => OpenFolder( menu.Target.FullName, AssetPackKind.EditorPack ) );
	}

	/// <summary>
	/// Opens the publisher for one folder beneath the current project's Assets or Editor root.
	/// </summary>
	public static WorkshopPublisher OpenFolder( string folder, AssetPackKind kind = AssetPackKind.AssetPack )
	{
		var rootPath = kind == AssetPackKind.EditorPack ? Project.Current.GetEditorPath() : Project.Current.GetAssetsPath();
		var rootName = kind == AssetPackKind.EditorPack ? "Editor" : "Assets";
		if ( !AssetPackContent.CanPublish( rootPath, folder, kind ) )
			throw new ArgumentException( $"Select a folder under the project's {rootName} directory.", nameof( folder ) );

		return OpenWindow( Project.Current, Path.TrimEndingDirectorySeparator( Path.GetFullPath( folder ) ), kind );
	}

	static WorkshopPublisher OpenWindow( Project project, string folder, AssetPackKind packKind = AssetPackKind.AssetPack )
	{
		var existing = PanelWindow.All.SelectMany( x => x.Root.Children ).OfType<WorkshopPublisher>()
			.FirstOrDefault( x => x.project == project && x.packKind == packKind && string.Equals( x.folder, folder, StringComparison.OrdinalIgnoreCase ) );
		if ( existing is not null )
		{
			existing.window.Focus();
			return existing;
		}

		var window = new PanelWindow( "Workshop Publisher", new Vector2( 670, 565 ) )
		{
			MinSize = new Vector2( 540, 460 ),
			CanMaximize = false
		};
		var panel = new WorkshopPublisher( window, project, folder, packKind ) { Parent = window.Root };
		window.MoveToCenter();
		window.Focus();
		_ = panel.LoadAsync();
		return panel;
	}

	string PackRootPath => packKind == AssetPackKind.EditorPack ? project.GetEditorPath() : project.GetAssetsPath();
	string PackRootName => packKind == AssetPackKind.EditorPack ? "Editor" : "Assets";
	string PackLabel => packKind == AssetPackKind.EditorPack ? "editor pack" : "asset pack";

	WorkshopPublisher( PanelWindow window, Project project, string folder, AssetPackKind packKind )
	{
		this.window = window;
		this.project = project;
		this.folder = folder;
		this.packKind = packKind;
		itemId = project.Config.GetMetaOrDefault( "WorkshopId", 0UL );
		addonTypes = new( project.Config.GetMetaOrDefault( ProjectPublisher.WorkshopTagsMetaKey, Array.Empty<string>() ) );
		StyleSheet.Load( "/styles/workshoppublisher.scss" );
		AddClass( "editor-window workshop-publisher" );
		window.OnCloseRequested = RequestClose;

		var tabs = Add.Panel( "tabbar" );
		detailsTab = tabs.AddChild( new PanelButton( "Details", null, "tab", () => ShowTab( false ) ) );
		filesTab = tabs.AddChild( new PanelButton( "Files", null, "tab", () => ShowTab( true ) ) );
		detailsTab.AddClass( "selected" );
		body = Add.Panel( "body" );
		files = Add.Panel( "files" );
		files.Style.Display = DisplayMode.None;

		var context = body.Add.Panel( "item-context" );
		if ( folder is not null )
		{
			AddRow( context, "Source folder" ).Add.Label( $"{PackRootName}/" + Path.GetRelativePath( PackRootPath, folder ).Replace( '\\', '/' ) );
			packPublisher = new AssetPackPublisher( folder, FileSystem.ProjectTemporary.GetFullPath( "/" ), FolderMetadata.GetWorkshopId, FolderMetadata.SetWorkshopId, packKind );
			itemId = packPublisher.ItemId;
		}

		var target = AddRow( context, "Workshop item" );
		var targetFields = target.Add.Panel( "target-fields" );
		items = targetFields.AddChild<PublisherDropDown>();
		items.AddClass( "item-picker" );
		items.Options = [new( "Create new item", "add", 0UL )];
		EnsureSelectedItem();
		items.Style.Display = folder is null ? DisplayMode.Flex : DisplayMode.None;
		items.ValueChanged = value =>
		{
			var selected = ulong.Parse( value );
			if ( selected == itemId || folder is not null ) return;

			itemId = selected;
			InvalidatePublisher();
			_ = LoadItemAsync();
		};
		itemDetails = targetFields.Add.Label( "Loading Workshop items…", "item-details" );
		if ( folder is not null )
		{
			asNew = targetFields.AddChild( new PanelButton( "Publish as new item…", null, "flatbutton", () =>
			{
				packPublisher.PublishAsNew();
				itemId = 0;
				titleEdited = false;
				descriptionEdited = false;
				error = null;
				_ = LoadItemAsync();
			} ) );
		}

		var identity = body.Add.Panel( "identity" );
		var previewField = AddRow( identity, "Preview image" );
		icon = previewField.AddChild( new PanelButton( "Choose image", "add_photo_alternate", "flatbutton icon-picker", ChooseIcon ) );
		icon.Tooltip = "Drop an image here, click to choose a file, or paste with Ctrl+V";
		icon.AddEventListener( "onrightclick", OpenPreviewMenu );
		icon.AddEventListener( "ondrop", OnPreviewDrop );
		icon.AddEventListener( "ondragleave", () => icon.RemoveClass( "drop-target" ) );
		window.Root.AddEventListener( "paste", e =>
		{
			if ( PastePreview() ) e.StopPropagation();
		} );
		var fields = identity.Add.Panel( "identity-fields" );
		title = AddRow( fields, "Title" ).AddChild( new TextEntry { Text = folder is null ? project.Config.Title : Path.GetFileName( folder ), MaxLength = 64 } );
		title.OnTextEdited = _ =>
		{
			titleEdited = true;
			InvalidatePublisher();
		};
		visibility = AddRow( fields, "Visibility" ).AddChild( new PublisherDropDown
		{
			Options =
			[
				new( "Public", "public", Storage.Visibility.Public ),
				new( "Friends only", "group", Storage.Visibility.FriendsOnly ),
				new( "Private", "lock", Storage.Visibility.Private ),
				new( "Unlisted", "link", Storage.Visibility.Unlisted )
			],
			Value = Storage.Visibility.Unlisted
		} );
		visibility.ValueChanged = _ =>
		{
			if ( loading ) return;
			visibilityChosen = true;
			error = null;
			UpdateControls();
		};

		addonTypeRow = AddRow( body, "Addon types" );
		addonTypeRow.Style.Display = DisplayMode.None;
		addonTypeChoices = addonTypeRow.Add.Panel( "buttongroup addon-type-choices" );

		if ( folder is not null )
		{
			var descriptionField = AddRow( body, "Description" );
			descriptionField.AddClass( "description-field" );
			description = descriptionField.AddChild( new TextEntry { Multiline = true, Placeholder = $"Describe this {PackLabel}…" } );
			description.OnTextEdited = _ => descriptionEdited = true;
		}

		notes = AddRow( body, "Change log" );
		notes.AddClass( "notes-row" );
		changes = notes.AddChild( new TextEntry { Multiline = true, Placeholder = "What changed? (optional)" } );
		message = Add.Label( "", "message" );
		progress = AddChild<PanelProgressBar>();
		var footer = Add.Panel( "footer" );
		status = footer.Add.Label( "Loading…", "status" );
		cancel = footer.AddChild( new PanelButton( "Cancel", null, "flatbutton", Cancel ) );
		upload = footer.AddChild( new PanelButton( "Upload update", "cloud_upload", "primarybutton", () => _ = UploadAsync() ) );
		UpdateControls();
	}

	static Panel AddRow( Panel parent, string label )
	{
		var row = parent.Add.Panel( "field-row" );
		row.Add.Label( label, "field-label" );
		return row;
	}

	sealed class PublisherDropDown : DropDown
	{
		/// <summary>
		/// Marks the current value separately from the hovered or keyboard-focused option.
		/// </summary>
		public override void Open()
		{
			if ( Disabled ) return;
			base.Open();
			Popup.AddClass( "dropdown publisher-menu" );
			Popup.SetClass( "workshop-item-menu", HasClass( "item-picker" ) );

			// A popup in its own window sizes to its contents, keep it as wide as the dropdown.
			Popup.Style.Width = Box.Rect.Width * ScaleFromScreen;

			for ( var i = 0; i < Options.Count; i++ )
			{
				var option = Popup.GetChild( i );
				option.AddClass( "row" );
				option.SetClass( "selected", Equals( Options[i].Value, Selected?.Value ) );
			}
		}
	}

	async Task LoadAsync()
	{
		try
		{
			if ( folder is not null )
			{
				await LoadItemAsync();
				return;
			}

			await LoadAddonTypesAsync();
			var publishedItems = await ProjectPublisher.GetPublishedWorkshopItemsAsync( project.Config.Type ).WaitAsync( lifetime.Token );
			items.Options = [new( "Create new item", "add", 0UL ), .. publishedItems.Select( x => new Sandbox.UI.Option( x.Title, WorkshopIcon( x.Thumb ), x.Id ) )];
			EnsureSelectedItem();
			await LoadItemAsync();
		}
		catch ( OperationCanceledException ) when ( lifetime.IsCancellationRequested ) { }
		catch ( Exception e )
		{
			error = e.Message;
		}
		finally
		{
			loading = false;
			if ( IsValid ) UpdateControls();
		}
	}

	async Task LoadAddonTypesAsync()
	{
		var target = project.Config.GetMetaOrDefault<string>( "ParentPackage", null );
		if ( string.IsNullOrWhiteSpace( target ) ) return;

		var game = await Package.FetchAsync( target, false, false ).WaitAsync( lifetime.Token );
		if ( game is null ) throw new InvalidOperationException( $"Couldn't load addon types for '{target}'." );

		var choices = game.Info.AddonTypes;
		addonTypes.IntersectWith( choices );
		foreach ( var type in choices )
		{
			var button = addonTypeChoices.AddChild( new PanelButton( type, () =>
			{
				if ( !addonTypes.Remove( type ) && addonTypes.Count < ProjectPublisher.MaxPickedWorkshopTags )
					addonTypes.Add( type );

				InvalidatePublisher();
			} ) );
			addonTypeButtons.Add( (type, button) );
		}

		addonTypeRow.Style.Display = choices.Length > 0 ? DisplayMode.Flex : DisplayMode.None;
	}

	async Task LoadItemAsync()
	{
		loading = true;
		itemInfo = null;
		UpdateControls();
		try
		{
			itemInfo = itemId == 0 ? null : await ProjectPublisher.GetWorkshopItemInfoAsync( itemId ).WaitAsync( lifetime.Token );
			visibility.Value = itemInfo?.Visibility ?? Storage.Visibility.Unlisted;
			visibilityChosen = false;
			// the picker already says it's a new item
			itemDetails.Text = itemId == 0 ? ""
				: itemInfo?.Title is not null ? $"Updated {itemInfo.Updated.Humanize()} · {itemInfo.Subscriptions:n0} subscribers"
				: $"Workshop item {itemId}";
			EnsureSelectedItem();
			if ( folder is not null )
			{
				title.Text = itemInfo?.Title ?? Path.GetFileName( folder );
				description.Text = itemInfo?.Description ?? "";
				itemDetails.Text = TargetDescription();
			}

			if ( thumbnail is null )
			{
				SetPreview( null );
				if ( !string.IsNullOrEmpty( itemInfo?.Thumb ) )
				{
					var bytes = await Http.RequestBytesAsync( itemInfo.Thumb ).WaitAsync( lifetime.Token );
					using var bitmap = Bitmap.CreateFromBytes( bytes );
					if ( bitmap is not null ) SetPreview( bitmap.ToTexture() );
				}
			}
		}
		catch ( OperationCanceledException ) when ( lifetime.IsCancellationRequested ) { }
		catch ( Exception e )
		{
			error = $"Couldn't load Workshop details: {e.Message}";
		}
		finally
		{
			loading = false;
			if ( IsValid ) UpdateControls();
		}
	}

	void EnsureSelectedItem()
	{
		var selected = items.Options.FirstOrDefault( x => Equals( x.Value, itemId ) );
		if ( selected is null )
		{
			selected = new( itemInfo?.Title ?? project.Config.Title ?? $"Workshop item {itemId}", WorkshopIcon( itemInfo?.Thumb ), itemId );
			items.Options.Add( selected );
		}

		if ( itemInfo is not null ) selected.Icon = WorkshopIcon( itemInfo.Thumb );
		items.Value = itemId;
		items.Icon = selected.Icon;
	}

	static string WorkshopIcon( string thumbnailUrl ) => string.IsNullOrEmpty( thumbnailUrl ) ? "image" : thumbnailUrl;

	static readonly string[] PreviewExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];

	void ChooseIcon()
	{
		// an asset's project has no folder of its own
		var directory = (project.RootDirectory ?? Project.Current.RootDirectory).FullName;
		var dialog = new FileDialog( null ) { Title = "Choose Workshop preview image", Directory = directory };
		dialog.SetFindFile();
		dialog.SetModeOpen();
		dialog.SetNameFilter( $"Image ({string.Join( " ", PreviewExtensions.Select( ext => $"*{ext}" ) )})" );
		if ( dialog.Execute() ) ApplyPreviewFile( dialog.SelectedFile );
	}

	void OnPreviewDrop( PanelEvent e )
	{
		if ( e is not DropEvent drop ) return;

		var path = drop.Files.Count == 1 ? drop.Files[0] : null;
		var accepted = !icon.Disabled && PreviewExtensions.Contains( Path.GetExtension( path ), StringComparer.OrdinalIgnoreCase );
		icon.SetClass( "drop-target", accepted && !drop.IsDrop );
		if ( !accepted ) return;

		drop.Action = Sandbox.UI.DropAction.Copy;
		drop.StopPropagation();
		if ( drop.IsDrop ) ApplyPreviewFile( path );
	}

	void ApplyPreviewFile( string path )
	{
		try
		{
			var bytes = File.ReadAllBytes( path );
			using var bitmap = Bitmap.CreateFromBytes( bytes ) ?? throw new InvalidOperationException( "Couldn't read that image." );
			ApplyPreview( bitmap, bytes );
		}
		catch ( Exception e )
		{
			error = e.Message;
			UpdateControls();
		}
	}

	void OpenPreviewMenu( PanelEvent e )
	{
		if ( icon.Disabled ) return;
		e.StopPropagation();

		var menu = new Sandbox.UI.Menu();
		menu.AddOption( "Paste from Clipboard", "content_paste", () => PastePreview() ).Enabled = EditorUtility.Clipboard.HasImage;
		menu.Closed += _ => menu.Delete( true );
		menu.Open( icon, Popup.PositionMode.UnderMouse );
	}

	bool PastePreview()
	{
		if ( !IsValid || icon.Disabled || !EditorUtility.Clipboard.HasImage ) return false;
		try
		{
			using var bitmap = EditorUtility.Clipboard.GetBitmap() ?? throw new InvalidOperationException( "Couldn't read the clipboard image." );
			ApplyPreview( bitmap, bitmap.ToPng() );
		}
		catch ( Exception e )
		{
			error = e.Message;
			UpdateControls();
		}

		return true;
	}

	void ApplyPreview( Bitmap bitmap, byte[] bytes )
	{
		using var square = ProjectPublisher.CropToSquare( bitmap );
		SetPreview( square.ToTexture() );
		thumbnail = bytes;
		InvalidatePublisher();
	}

	void SetPreview( Texture texture )
	{
		icon.Style.BackgroundImage = texture;
		preview?.Dispose();
		preview = texture;
		icon.SetClass( "has-preview", texture is not null );
		icon.Text = texture is null ? "Choose image" : "Change image";
	}

	void InvalidatePublisher()
	{
		publisher = null;
		error = null;
		UpdateControls();
	}

	string ValidationError()
	{
		if ( folder is not null )
		{
			if ( packPublisher.NeedsLink ) return null;
			if ( itemId != 0 && !packPublisher.FirstSubmission && itemInfo?.Tags is null )
				return "Couldn’t read the linked item. Reopen to retry, or choose Publish as new item…";
			return string.IsNullOrWhiteSpace( title.Text ) ? $"Give the {PackLabel} a title." : null;
		}

		if ( project.Config.IsStandaloneOnly ) return "Projects with the whitelist disabled cannot be published.";
		if ( string.IsNullOrWhiteSpace( title.Text ) ) return "Give the addon a title.";
		var config = new Sandbox.DataModel.ProjectConfig { Title = title.Text.Trim() };
		return EditorTypeLibrary.GetType<Sandbox.DataModel.ProjectConfig>().GetProperty( nameof( config.Title ) ).CheckValidationAttributes( config, out var errors ) ? null : string.Join( "\n", errors );
	}

	string TargetDescription()
	{
		if ( itemId == 0 ) return "New item";
		return $"{itemInfo?.Title ?? "Workshop item"} · {itemId}";
	}

	void UpdateControls()
	{
		var locked = loading || uploading || published;
		items.Disabled = locked;
		itemDetails.Style.Display = string.IsNullOrEmpty( itemDetails.Text ) ? DisplayMode.None : DisplayMode.Flex;
		if ( description is not null ) description.Disabled = locked;
		if ( asNew is not null )
		{
			asNew.Style.Display = itemId != 0 && !packPublisher.NeedsLink && !published ? DisplayMode.Flex : DisplayMode.None;
			asNew.Disabled = locked;
			notes.Style.Display = itemId != 0 && !packPublisher.FirstSubmission ? DisplayMode.Flex : DisplayMode.None;
		}

		filesTab.Disabled = loading || uploading;
		detailsTab.Disabled = loading || uploading;
		visibility.Disabled = locked;
		title.Disabled = locked;
		changes.Disabled = locked;
		icon.Disabled = locked;

		foreach ( var (type, button) in addonTypeButtons )
		{
			var selected = addonTypes.Contains( type );
			button.Active = selected;
			button.Disabled = locked || (!selected && addonTypes.Count >= ProjectPublisher.MaxPickedWorkshopTags);
		}

		var validation = locked ? null : ValidationError();
		upload.Disabled = loading || uploading || validation is not null;
		upload.Text = published ? "View on Workshop" : packPublisher?.NeedsLink == true ? "Save item link" : uploading ? "Uploading…" : itemId == 0 ? "Create item" : "Upload update";
		cancel.Disabled = false;
		cancel.Text = published ? "Close" : uploading ? "Cancel upload" : "Cancel";
		message.Text = error ?? validation ?? (locked ? null : itemInfo?.Warning) ?? "";
		message.Style.Display = string.IsNullOrEmpty( message.Text ) ? DisplayMode.None : DisplayMode.Flex;
		progress.Style.Display = uploading ? DisplayMode.Flex : DisplayMode.None;
		status.Text = published ? "Published to Workshop" : loading ? "Loading…" : uploading ? "Preparing files…" : "Ready to upload";
	}

	async Task UploadAsync()
	{
		if ( published )
		{
			EditorUtility.OpenFolder( folder is null ? publisher.WorkshopUrl : $"https://steamcommunity.com/sharedfiles/filedetails/?id={itemId}" );
			return;
		}
		if ( loading || uploading || ValidationError() is not null ) return;

		uploading = true;
		error = null;
		using var cancellation = CancellationTokenSource.CreateLinkedTokenSource( lifetime.Token );
		uploadCancellation = cancellation;
		UpdateControls();
		try
		{
			if ( folder is not null )
			{
				if ( !packPublisher.NeedsLink ) await PrepareAsync( cancellation.Token );
				var first = packPublisher.FirstSubmission;
				var details = new AssetPackPublisher.Details(
					first || titleEdited ? title.Text.Trim() : null,
					first || descriptionEdited ? description.Text : null,
					first || visibilityChosen ? Enum.Parse<Storage.Visibility>( visibility.Value.ToString() ) : null,
					thumbnail, first ? "" : changes.Text, itemInfo?.Tags );
				await packPublisher.PublishAsync( pack?.Content, details, cancellation.Token );
			}
			else
			{
				await PrepareAsync( cancellation.Token );
				project.Config.Title = title.Text.Trim();
				project.Config.SetMeta( ProjectPublisher.WorkshopTagsMetaKey, addonTypes.Order().ToArray() );
				await EditorUtility.Projects.Updated( project );

				publisher.SetChangeDetails( $"Changes on {DateTime.UtcNow:yyyy-MM-dd}", changes.Text );
				if ( itemId == 0 || itemInfo?.Visibility is not null || visibilityChosen )
					publisher.SetWorkshopVisibility( Enum.Parse<Storage.Visibility>( visibility.Value.ToString() ) );
				await publisher.Publish( cancel: cancellation.Token );
			}

			published = true;
		}
		catch ( OperationCanceledException ) when ( cancellation.IsCancellationRequested )
		{
			error = "Upload cancelled. You can try again.";
		}
		catch ( Exception e )
		{
			Log.Warning( e, "Workshop upload failed" );
			error = e.Message;
			if ( folder is not null )
			{
				pack = null;
			}
			else if ( publisher?.WorkshopTargetItemId is not > 0 )
			{
				publisher = null;
			}
		}
		finally
		{
			// Steam may have accepted a new item before a later dependency update failed.
			if ( publisher?.WorkshopTargetItemId is > 0 ) itemId = publisher.WorkshopTargetItemId;
			if ( packPublisher is not null )
			{
				itemId = packPublisher.ItemId;
				itemDetails.Text = TargetDescription();
			}

			uploading = false;
			uploadCancellation = null;
			if ( IsValid )
			{
				EnsureSelectedItem();
				UpdateControls();
				if ( !published ) ShowTab( false );
				if ( closeAfterUpload && packPublisher?.NeedsLink != true ) window.Dispose();
				closeAfterUpload = false;
			}
		}
	}

	void Cancel()
	{
		if ( uploading )
		{
			uploadCancellation?.Cancel();
			return;
		}
		window.RequestClose();
	}

	bool RequestClose()
	{
		if ( !uploading ) return true;
		closeAfterUpload = true;
		uploadCancellation?.Cancel();
		return false;
	}

	/// <summary>
	/// Shows progress without rebuilding the form or disturbing its inputs.
	/// </summary>
	public override void Tick()
	{
		base.Tick();
		if ( !uploading ) return;
		if ( packPublisher is not null )
		{
			status.Text = packPublisher.Submitting ? "Waiting for Steam…" : "Preparing files…";
			progress.Fraction = packPublisher.Progress;
			cancel.Disabled = packPublisher.Submitting;
			return;
		}

		if ( publisher is null ) return;
		status.Text = publisher.WorkshopUploadStatus ?? "Preparing files…";
		progress.Fraction = publisher.WorkshopProgress;
	}

	/// <summary>
	/// Stops pending lookups and releases the icon when the window closes.
	/// </summary>
	public override void OnDeleted()
	{
		lifetime.Cancel();
		lifetime.Dispose();
		preview?.Dispose();
		base.OnDeleted();
	}
}
