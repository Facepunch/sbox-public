using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;
using System.IO;

namespace Editor.AnimGraph;

internal sealed class ImportAnimationDialog : AnimationDialog
{
	private readonly AnimationImportBatch _batch;
	private readonly Panel _settings, _details;
	private readonly UI.TreeView<AnimationImportEntry> _queue;
	private readonly UI.TextEntry _directory;
	private readonly UI.Label _status, _detailStatus;
	private readonly UI.Button _import, _cancel;
	private Dictionary<AnimationImportEntry, string> _errors = [];
	private AnimationImportEntry _selected;

	public Action<IReadOnlyList<Asset>> Imported { get; set; }

	[Event( "asset.createoptions" )]
	private static void AddCreateOption( List<CreateAsset.Entry> entries )
	{
		entries.Add( new CreateAsset.Entry
		{
			Name = "Animation Clip",
			Icon = "movie",
			Category = "Animation",
			Action = folder => new ImportAnimationDialog( folder.FullName ).Show()
		} );
	}

	[Event( "asset.contextmenu", Priority = 50 )]
	private static void AddSourceOption( AssetContextMenu context )
	{
		if ( context.SelectedList.Count == 0 || context.SelectedList.Any( entry => entry.FileInfo is not { } file
			|| Path.GetExtension( file.Name ).ToLowerInvariant() is not (".fbx" or ".dmx" or ".smd") ) )
			return;

		var sources = context.SelectedList.Select( entry => entry.FileInfo.FullName ).ToArray();
		context.Menu.AddOption( sources.Length == 1 ? "Create Animation Clip" : "Create Animation Clips", "movie", () =>
		{
			var assetsDirectory = Path.GetFullPath( Project.Current.GetAssetsPath() );
			var directory = Path.GetDirectoryName( sources[0] );
			var relative = Path.GetRelativePath( assetsDirectory, directory );
			if ( Path.IsPathRooted( relative ) || relative == ".." || relative.StartsWith( $"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal ) )
				directory = assetsDirectory;

			var dialog = new ImportAnimationDialog( directory );
			dialog.AddSources( sources );
			dialog.Show();
		} );
	}

	public ImportAnimationDialog( string directory, string skeletonName = "" )
		: base( "Import Animations", "movie", new( 880, 800 ), new( 720, 600 ) )
	{
		_batch = new AnimationImportBatch( Project.Current.GetAssetsPath(), directory, skeletonName );
		_settings = Body.Add.Panel();
		_settings.Style.FlexDirection = FlexDirection.Column;
		_settings.Style.RowGap = 6;
		var serialized = EditorTypeLibrary.GetSerializedObject( _batch.Settings );
		if ( string.IsNullOrWhiteSpace( skeletonName ) )
			Sheet( _settings, serialized, nameof( ClipDocument.SkeletonName ), nameof( ClipDocument.ImportScale ) );
		else
		{
			_settings.Add.Label( $"Skeleton · {skeletonName}" );
			Sheet( _settings, serialized, nameof( ClipDocument.ImportScale ) );
		}
		serialized.OnPropertyChanged += _ => Refresh();
		var destination = _settings.AddChild<UI.Toolbar>();
		_directory = destination.AddChild( new UI.TextEntry { Text = directory, Placeholder = "Output folder" } );
		_directory.Style.FlexGrow = 1;
		_directory.OnTextEdited = value => { _batch.OutputDirectory = value; Refresh(); };
		destination.AddButton( "Browse…", "folder_open", ChooseDirectory );
		destination.AddButton( "Add Files…", "add", ChooseSources );
		Body.Add.Label( "Select a clip to edit its settings. Press F2 to rename it or uncheck it to skip it." );
		_queue = Body.AddChild( new UI.TreeView<AnimationImportEntry>
		{
			ShowCheckboxes = true,
			CanRename = entry => !_batch.IsRunning && entry.Asset == null && entry.Document.FilePath == null,
			OnRename = (entry, value) => { entry.Name = value; Refresh(); },
			OnSelect = ShowDetails,
			OnCheckChanged = (entry, value) =>
			{
				if ( !_batch.IsRunning && entry.Asset == null ) entry.Included = value;
				else _queue.SetChecked( entry, entry.Included );
				ShowDetails( _selected );
			},
			OnRow = BindRow
		} );
		_queue.Style.FlexGrow = 1;
		_queue.Style.MinHeight = 105;
		_details = Body.Add.Panel();
		_details.Style.FlexDirection = FlexDirection.Column;
		_details.Style.MaxHeight = Length.Percent( 47 );
		_details.Style.Overflow = OverflowMode.Scroll;
		_detailStatus = Body.Add.Label( "" );
		_detailStatus.Style.FontColor = GraphColors.Red;
		_status = Body.Add.Label( "" );
		_cancel = Actions.AddButton( "Cancel", "close", CancelOrClose );
		_import = Actions.AddButton( "Import", "file_download", () => _ = ImportAsync() );
		Host.OnCloseRequested = () =>
		{
			if ( !_batch.IsRunning ) return true;
			CancelOrClose();
			return false;
		};
		Refresh();
	}

	private async void ChooseSources()
	{
		var paths = await Host.PickOpenFiles( _batch.OutputDirectory, "Animation source|fbx;dmx;smd" );
		if ( IsValid && paths is { Length: > 0 } ) AddSources( paths );
	}

	private void AddSources( IEnumerable<string> sources )
	{
		_batch.AddSources( sources );
		_selected ??= _batch.Entries.FirstOrDefault();
		RebuildQueue();
	}

	private async void ChooseDirectory()
	{
		var path = await Host.PickFolder( _batch.OutputDirectory );
		if ( !IsValid || string.IsNullOrWhiteSpace( path ) ) return;
		_directory.Text = _batch.OutputDirectory = path;
		Refresh();
	}

	private void RebuildQueue()
	{
		_queue.Roots = _batch.Entries;
		_queue.ClearChecks();
		foreach ( var entry in _batch.Entries ) _queue.SetChecked( entry, entry.Included );
		_queue.Refresh();
		ShowDetails( _selected );
		if ( _selected != null ) _queue.Select( _selected );
	}

	private void BindRow( TreeRow row, AnimationImportEntry entry )
	{
		row.Text = entry.Name;
		if ( row.UserData is not ValueTuple<UI.Label, UI.Label, UI.Button> controls )
		{
			var source = row.Content.Add.Label( "" );
			source.Style.Width = Length.Percent( 35 );
			source.Style.Overflow = OverflowMode.Hidden;
			var status = row.Content.Add.Label( "" );
			status.Style.Width = 115;
			var remove = row.Content.AddChild( new UI.Button( "", "close", () =>
			{
				if ( _batch.IsRunning ) return;
				var item = _queue.GetRowItem( row.RowIndex );
				_batch.Entries.Remove( item );
				if ( _selected == item ) _selected = _batch.Entries.FirstOrDefault();
				RebuildQueue();
			} ) );
			remove.Tooltip = "Remove from queue. Files already saved are kept.";
			row.UserData = controls = (source, status, remove);
		}

		var error = entry.Asset == null && entry.Included ? _errors.GetValueOrDefault( entry ) ?? entry.Error : null;
		controls.Item1.Text = Path.GetFileName( entry.Source );
		controls.Item1.Tooltip = entry.Source;
		controls.Item2.Text = entry.Asset != null ? "Imported" : entry.IsImporting ? "Importing..." : !entry.Included ? "Skipped"
			: entry.Error != null ? "Failed" : error != null ? "Needs attention" : "Ready";
		controls.Item2.Style.FontColor = error != null ? GraphColors.Red : entry.Asset != null ? GraphColors.Green : GraphColors.Muted;
		controls.Item3.Disabled = _batch.IsRunning;
		row.Tooltip = error ?? entry.OutputPath ?? entry.Source;
	}

	private void ShowDetails( AnimationImportEntry entry )
	{
		_selected = entry;
		_details.DeleteChildren( true );
		if ( entry == null || !entry.Included || entry.Asset != null || _batch.IsRunning )
		{
			Refresh();
			return;
		}
		var serialized = EditorTypeLibrary.GetSerializedObject( entry.Document );
		var bar = _details.AddChild<UI.Toolbar>();
		bar.Add.Label( Path.GetFileName( entry.Source ) );
		bar.AddSpacer();
		bar.AddButton( "Add All Takes", "playlist_add", () =>
		{
			try
			{
				_batch.AddAllTakes( entry );
				HideError();
				RebuildQueue();
			}
			catch ( InvalidOperationException exception )
			{
				ShowError( exception.Message );
			}
		} ).Disabled = entry.Document.GetAnimationTakes().Count < 2;
		Sheet( _details, serialized, nameof( ClipDocument.Take ), nameof( ClipDocument.Reverse ),
			nameof( ClipDocument.FrameRange ), nameof( ClipDocument.StartFrame ), nameof( ClipDocument.EndFrame ),
			nameof( ClipDocument.DurationOverride ) );
		serialized.OnPropertyChanged += _ => Refresh();
		Refresh();
	}

	private void Refresh()
	{
		var settingsError = _batch.ValidateSettings();
		var errors = _batch.ValidateEntries();
		var pending = _batch.Entries.Where( entry => entry.Included && entry.Asset is null ).ToArray();
		var invalid = pending.Count( entry => errors[entry] is not null );
		var imported = _batch.Entries.Count( entry => entry.Asset is not null );
		var failed = pending.Count( entry => entry.Error is not null );
		_errors = errors;
		_queue.Refresh();
		_settings.Style.Display = _batch.IsRunning ? DisplayMode.None : DisplayMode.Flex;
		_details.Style.Display = !_batch.IsRunning && _selected is { Asset: null, Included: true } ? DisplayMode.Flex : DisplayMode.None;
		_detailStatus.Text = _selected == null ? "" : errors.GetValueOrDefault( _selected ) ?? _selected.Error ?? "";
		_detailStatus.Style.Display = _detailStatus.Text.Length > 0 ? DisplayMode.Flex : DisplayMode.None;
		_import.Disabled = _batch.IsRunning || settingsError != null || invalid > 0 || pending.Length == 0;
		var action = failed > 0 && failed == pending.Length ? "Retry" : "Import";
		_import.Text = $"{action} {pending.Length} Clip{(pending.Length == 1 ? "" : "s")}";
		_import.Tooltip = settingsError ?? (invalid > 0 ? "Rename, correct or uncheck the clips marked Needs attention." : "Import checked clips. Completed clips are not imported again.");
		_cancel.Text = _batch.IsRunning ? _batch.CancelRequested ? "Stopping..." : "Stop After Current Clip" : imported > 0 ? "Close" : "Cancel";
		_cancel.Disabled = _batch.IsRunning && _batch.CancelRequested;
		_status.Text = _batch.IsRunning ? $"{_batch.ProcessedCount} / {_batch.TotalCount} processed. {_batch.Entries.FirstOrDefault( entry => entry.IsImporting )?.Name ?? "Preparing"}..."
			: _batch.Entries.Count == 0 ? "Add animation files to get started."
			: $"{imported} imported, {failed} failed, {pending.Length - failed} pending, {_batch.Entries.Count( entry => !entry.Included )} skipped."
				+ (settingsError is not null ? $" {settingsError}" : invalid > 0 ? $" {invalid} clip(s) need attention; hover their status for details." : "");
	}

	private async Task ImportAsync()
	{
		HideError();
		try
		{
			var imported = await _batch.ImportAsync( _ =>
			{
				if ( this.IsValid() )
					Refresh();
			} );
			if ( MainAssetBrowser.Instance?.Local is { IsValid: true } browser )
			{
				foreach ( var asset in imported )
					browser.OnAssetCreated( asset, asset.GetSourceFile( true ) );
			}
			if ( imported.Count > 0 )
				Imported?.Invoke( imported );
			if ( !this.IsValid() )
				return;
			if ( imported.Count > 0 && _batch.Entries.Count == 1 )
			{
				if ( Imported is null )
					imported[0].OpenInEditor();
				Close();
				return;
			}
			Refresh();
		}
		catch ( InvalidOperationException exception )
		{
			Log.Warning( exception, "AnimGraph: could not start animation import" );
			if ( this.IsValid() )
			{
				ShowError( exception.Message );
				Refresh();
			}
		}
	}

	private void CancelOrClose()
	{
		if ( !_batch.IsRunning )
		{
			Close();
			return;
		}
		_batch.CancelRequested = true;
		Refresh();
	}

	public override void OnDeleted()
	{
		_batch.CancelRequested = true;
		base.OnDeleted();
	}
}
