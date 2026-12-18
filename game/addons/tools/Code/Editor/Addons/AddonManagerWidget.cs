using System;
using System.Threading;

namespace Editor;

/// <summary>
/// Manages local-disk and Steam Workshop addons for the active game at editor runtime.
/// </summary>
public sealed class AddonManagerWidget : Widget
{
	readonly LineEdit _searchEdit;
	readonly IconButton _reloadButton;
	readonly IconButton _addFolderButton;
	readonly ScrollArea _scrollArea;
	readonly Widget _listCanvas;
	readonly Label _statusLabel;
	readonly Widget _playNotice;

	IReadOnlyList<EditorUtility.Addons.LocalAddonEntry> _localEntries = [];
	EditorUtility.Addons.WorkshopAddonEntry[] _workshopEntries = [];
	bool _loadingWorkshop;
	bool _busy;
	string _workshopError;
	string _statusText;
	CancellationTokenSource _queryCts;

	/// <summary>
	/// Optional callback invoked around modal file dialogs so a host <see cref="PopupWidget"/>
	/// can temporarily suppress auto-destruction when focus moves to the OS file picker.
	/// </summary>
	public Action<bool> OnModalDialogOpenChanged { get; set; }

	public AddonManagerWidget( Widget parent = null ) : base( parent )
	{
		Layout = Layout.Column();
		Layout.Spacing = 6;
		Layout.Margin = 8;

		// Top bar: Search + Reload + Add Local
		var topBar = Layout.AddRow();
		topBar.Spacing = 4;

		_searchEdit = topBar.Add( new LineEdit( this )
		{
			PlaceholderText = "Search addons...",
			FixedHeight = Theme.RowHeight
		}, 1 );
		_searchEdit.TextChanged += _ => RebuildList();

		_reloadButton = topBar.Add( new IconButton( "refresh", () => _ = RefreshAndReloadAsync(), this )
		{
			ToolTip = "Reload mounted local addons and refresh Workshop list",
			FixedSize = Theme.RowHeight
		} );

		_addFolderButton = topBar.Add( new IconButton( "create_new_folder", () => _ = BrowseLocalAddonAsync(), this )
		{
			ToolTip = "Add local addon project (.sbproj) or Assets folder",
			FixedSize = Theme.RowHeight
		} );

		// Play mode banner
		_playNotice = Layout.Add( new Widget( this ) );
		_playNotice.Layout = Layout.Row();
		_playNotice.Layout.Margin = new Sandbox.UI.Margin( 8, 5 );
		_playNotice.Layout.Spacing = 6;
		_playNotice.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.Blue.WithAlpha( 0.16f ) );
			Paint.DrawRect( _playNotice.LocalRect, Theme.ControlRadius );
			return true;
		};
		var noticeIcon = _playNotice.Layout.Add( new Label( "info", _playNotice ) );
		noticeIcon.SetStyles( $"font-family: 'Material Symbols Outlined'; font-size: 14px; color: {Theme.Blue.Hex};" );
		var noticeText = _playNotice.Layout.Add( new Label( "Playing: .csx edits hotload live; Stop & Play to reset spawned entities.", _playNotice ), 1 );
		noticeText.Color = Theme.TextLight;
		noticeText.WordWrap = true;
		_playNotice.Visible = Game.IsPlaying;

		// Scrollable body
		_scrollArea = Layout.Add( new ScrollArea( this ), 1 );
		_scrollArea.HorizontalScrollbarMode = ScrollbarMode.Off;
		_scrollArea.VerticalScrollbarMode = ScrollbarMode.Auto;
		_scrollArea.MinimumHeight = 260;

		_listCanvas = new Widget( _scrollArea )
		{
			Layout = Layout.Column(),
			HorizontalSizeMode = SizeMode.Flexible
		};
		_listCanvas.Layout.Spacing = 4;
		_listCanvas.Layout.Margin = new Sandbox.UI.Margin( 2, 2, 6, 2 );
		_scrollArea.Canvas = _listCanvas;

		// Footer status
		var footer = Layout.AddRow();
		footer.Spacing = 6;
		_statusLabel = footer.Add( new Label( "", this ) { HorizontalSizeMode = SizeMode.CanShrink }, 1 );
		_statusLabel.Color = Theme.TextLight;

		RefreshLocalEntries();
		UpdateStatusText();
		RebuildList();
		_ = FetchWorkshopAddonsAsync();
	}

	public override void OnDestroyed()
	{
		_queryCts?.Cancel();
		_queryCts?.Dispose();
		_queryCts = null;
		base.OnDestroyed();
	}

	[Event( "addons.changed" )]
	void OnAddonsChanged()
	{
		if ( !IsValid ) return;
		RefreshLocalEntries();
		UpdateStatusText();
		RebuildList();
	}

	[EditorEvent.Frame]
	void OnFrame()
	{
		if ( _playNotice.IsValid() && _playNotice.Visible != Game.IsPlaying )
		{
			_playNotice.Visible = Game.IsPlaying;
		}
	}

	void RefreshLocalEntries()
	{
		_localEntries = EditorUtility.Addons.GetLocalAddons();
	}

	async Task FetchWorkshopAddonsAsync()
	{
		_queryCts?.Cancel();
		_queryCts?.Dispose();
		_queryCts = new CancellationTokenSource();
		var token = _queryCts.Token;

		_loadingWorkshop = true;
		_workshopError = null;
		if ( IsValid ) RebuildList();

		try
		{
			var items = await EditorUtility.Addons.GetSubscribedWorkshopAddonsAsync( token );
			if ( token.IsCancellationRequested || !IsValid ) return;

			_workshopEntries = items;
		}
		catch ( OperationCanceledException )
		{
			return;
		}
		catch ( Exception e )
		{
			if ( !IsValid ) return;
			Log.Warning( e, "Failed to query subscribed Workshop addons" );
			_workshopError = "Couldn't load subscribed Workshop addons from Steam.";
		}
		finally
		{
			if ( !token.IsCancellationRequested && IsValid )
			{
				_loadingWorkshop = false;
				RefreshLocalEntries();
				UpdateStatusText();
				RebuildList();
			}
		}
	}

	async Task RefreshAndReloadAsync()
	{
		if ( _busy ) return;

		SetBusy( true, "Reloading mounted local addons..." );
		try
		{
			await EditorUtility.Addons.ReloadAllLocalAddonsAsync();
			await FetchWorkshopAddonsAsync();
			SetStatus( "Addons refreshed." );
		}
		catch ( Exception e )
		{
			Log.Warning( e, "Failed to reload addons" );
			SetStatus( $"Reload failed: {e.Message}" );
		}
		finally
		{
			SetBusy( false );
		}
	}

	async Task BrowseLocalAddonAsync()
	{
		if ( _busy ) return;

		string selectedPath = null;
		OnModalDialogOpenChanged?.Invoke( true );
		try
		{
			var fd = new FileDialog( this )
			{
				Title = "Select Local Addon (.sbproj) or Folder",
				Directory = Project.Current is not null
					? System.IO.Path.GetDirectoryName( Project.Current.GetRootPath() )
					: Environment.GetFolderPath( Environment.SpecialFolder.MyDocuments )
			};
			fd.SetFindExistingFile();
			fd.SetNameFilter( "s&box Project (*.sbproj);;All Files (*.*)" );

			if ( fd.Execute() )
			{
				selectedPath = fd.SelectedFile;
			}
		}
		finally
		{
			OnModalDialogOpenChanged?.Invoke( false );
		}

		if ( string.IsNullOrWhiteSpace( selectedPath ) || !IsValid ) return;

		SetBusy( true, "Mounting local addon..." );
		try
		{
			var added = await EditorUtility.Addons.AddLocalAddonAsync( selectedPath, enableImmediately: true );
			if ( added is null )
			{
				SetStatus( "Selected path does not contain a valid Assets folder." );
			}
			else
			{
				SetStatus( $"Mounted local addon '{added.Title}'." );
			}

			await FetchWorkshopAddonsAsync();
		}
		catch ( Exception e )
		{
			Log.Warning( e, "Failed to add local addon" );
			SetStatus( $"Couldn't add local addon: {e.Message}" );
		}
		finally
		{
			SetBusy( false );
		}
	}

	async Task ToggleLocalAsync( EditorUtility.Addons.LocalAddonEntry entry, bool enabled )
	{
		if ( _busy ) return;

		SetBusy( true, enabled ? $"Mounting {entry.Title}..." : $"Unmounting {entry.Title}..." );
		try
		{
			var ok = await EditorUtility.Addons.SetLocalAddonEnabledAsync( entry.Key, enabled );
			SetStatus( enabled
				? (ok ? $"Mounted local '{entry.Title}'." : $"Failed to mount '{entry.Title}'.")
				: $"Unmounted local '{entry.Title}'." );

			await FetchWorkshopAddonsAsync();
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Failed to toggle local addon '{entry.Title}'" );
			SetStatus( $"Error: {e.Message}" );
		}
		finally
		{
			SetBusy( false );
		}
	}

	async Task ReloadLocalAsync( EditorUtility.Addons.LocalAddonEntry entry )
	{
		if ( _busy ) return;

		SetBusy( true, $"Reloading {entry.Title}..." );
		try
		{
			await EditorUtility.Addons.ReloadLocalAddonAsync( entry.Key );
			SetStatus( $"Reloaded '{entry.Title}'." );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Failed to reload local addon '{entry.Title}'" );
			SetStatus( $"Reload error: {e.Message}" );
		}
		finally
		{
			SetBusy( false );
		}
	}

	async Task RemoveLocalAsync( EditorUtility.Addons.LocalAddonEntry entry )
	{
		if ( _busy ) return;

		SetBusy( true, $"Removing {entry.Title}..." );
		try
		{
			await EditorUtility.Addons.RemoveLocalAddonAsync( entry.Key );
			SetStatus( $"Removed '{entry.Title}'." );
			await FetchWorkshopAddonsAsync();
		}
		finally
		{
			SetBusy( false );
		}
	}

	async Task ToggleWorkshopAsync( EditorUtility.Addons.WorkshopAddonEntry entry, bool enabled )
	{
		if ( _busy ) return;

		SetBusy( true, enabled ? $"Mounting {entry.Title}..." : $"Unmounting {entry.Title}..." );
		try
		{
			var ok = await EditorUtility.Addons.SetWorkshopAddonEnabledAsync( entry.Id, enabled );
			SetStatus( enabled
				? (ok ? $"Mounted '{entry.Title}'." : $"Failed to mount '{entry.Title}'.")
				: $"Unmounted '{entry.Title}'." );

			await FetchWorkshopAddonsAsync();
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Failed to toggle Workshop addon '{entry.Title}'" );
			SetStatus( $"Error: {e.Message}" );
		}
		finally
		{
			SetBusy( false );
		}
	}

	async Task SetAllWorkshopAsync( bool enabled )
	{
		if ( _busy ) return;

		SetBusy( true, enabled ? "Enabling all Workshop addons..." : "Disabling all Workshop addons..." );
		try
		{
			await EditorUtility.Addons.SetAllWorkshopAddonsEnabledAsync( enabled );
			SetStatus( enabled ? "Enabled all Workshop addons." : "Disabled all Workshop addons." );
			await FetchWorkshopAddonsAsync();
		}
		finally
		{
			SetBusy( false );
		}
	}

	void SetBusy( bool busy, string message = null )
	{
		_busy = busy;
		if ( message is not null ) _statusText = message;

		if ( IsValid )
		{
			_reloadButton.Enabled = !busy;
			_addFolderButton.Enabled = !busy;
			UpdateStatusText();
			RebuildList();
		}
	}

	void SetStatus( string message )
	{
		_statusText = message;
		if ( IsValid ) UpdateStatusText();
	}

	void UpdateStatusText()
	{
		if ( !_statusLabel.IsValid() ) return;

		if ( !string.IsNullOrEmpty( _statusText ) )
		{
			_statusLabel.Text = _statusText;
			return;
		}

		var localCount = EditorUtility.Addons.MountedLocalCount;
		var workshopCount = EditorUtility.Addons.MountedWorkshopCount;
		_statusLabel.Text = $"{localCount} local, {workshopCount} workshop mounted — local .csx edits hotload automatically.";
	}

	bool MatchesSearch( string title, string subtitle )
	{
		var filter = _searchEdit?.Text?.Trim();
		if ( string.IsNullOrEmpty( filter ) ) return true;

		return (title?.Contains( filter, StringComparison.OrdinalIgnoreCase ) == true)
			|| (subtitle?.Contains( filter, StringComparison.OrdinalIgnoreCase ) == true);
	}

	void RebuildList()
	{
		if ( !_listCanvas.IsValid() ) return;

		_listCanvas.Layout.Clear( true );

		var gameIdent = EditorUtility.Addons.TargetGameIdent;
		if ( string.IsNullOrWhiteSpace( gameIdent ) )
		{
			var empty = _listCanvas.Layout.Add( new Label( "The active game does not support addons.", _listCanvas ) );
			empty.Color = Theme.TextLight;
			_listCanvas.Layout.AddStretchCell();
			return;
		}

		// --- Section 1: Local Disk Projects ---
		AddSectionHeader( $"LOCAL PROJECTS ({gameIdent})" );

		var localMatches = _localEntries.Where( x => MatchesSearch( x.Title, x.RootPath ) ).ToList();
		if ( localMatches.Count == 0 )
		{
			var hint = _listCanvas.Layout.Add( new Label(
				_localEntries.Count == 0
					? "No local projects targeting this game were found. Click + to add a local .sbproj."
					: "No local projects match your search.",
				_listCanvas ) );
			hint.Color = Theme.TextDisabled;
			hint.Margin = 6;
			hint.WordWrap = true;
		}
		else
		{
			foreach ( var entry in localMatches )
			{
				_listCanvas.Layout.Add( CreateLocalRow( entry ) );
			}
		}

		_listCanvas.Layout.AddSpacingCell( 8 );

		// --- Section 2: Subscribed Steam Workshop Addons ---
		var wsHeader = AddSectionHeader( $"SUBSCRIBED WORKSHOP ADDONS ({_workshopEntries.Length})" );
		if ( _workshopEntries.Length > 0 )
		{
			var allOn = new Button( "All On", _listCanvas )
			{
				FixedHeight = 20,
				Enabled = !_busy,
				Clicked = () => _ = SetAllWorkshopAsync( true )
			};
			allOn.SetStyles( "padding: 0 6px; font-size: 10px;" );
			wsHeader.Add( allOn );

			var allOff = new Button( "All Off", _listCanvas )
			{
				FixedHeight = 20,
				Enabled = !_busy,
				Clicked = () => _ = SetAllWorkshopAsync( false )
			};
			allOff.SetStyles( "padding: 0 6px; font-size: 10px;" );
			wsHeader.Add( allOff );
		}

		if ( _loadingWorkshop && _workshopEntries.Length == 0 )
		{
			var loading = _listCanvas.Layout.Add( new Label( "Loading subscribed Workshop addons...", _listCanvas ) );
			loading.Color = Theme.TextDisabled;
			loading.Margin = 6;
		}
		else if ( _workshopError is not null )
		{
			var err = _listCanvas.Layout.Add( new Label( _workshopError, _listCanvas ) );
			err.Color = Theme.Red;
			err.Margin = 6;
			err.WordWrap = true;
		}
		else
		{
			var wsMatches = _workshopEntries.Where( x => MatchesSearch( x.Title, $"{x.Author} {x.Id}" ) ).ToList();
			if ( wsMatches.Count == 0 )
			{
				var empty = _listCanvas.Layout.Add( new Label(
					_workshopEntries.Length == 0
						? "No subscribed Workshop addons for this game."
						: "No subscribed Workshop addons match your search.",
					_listCanvas ) );
				empty.Color = Theme.TextDisabled;
				empty.Margin = 6;
			}
			else
			{
				foreach ( var entry in wsMatches )
				{
					_listCanvas.Layout.Add( CreateWorkshopRow( entry ) );
				}
			}
		}

		_listCanvas.Layout.AddStretchCell();
	}

	Layout AddSectionHeader( string title )
	{
		var row = _listCanvas.Layout.AddRow();
		row.Margin = new Sandbox.UI.Margin( 4, 4, 2, 2 );
		row.Spacing = 4;

		var label = row.Add( new Label( title, _listCanvas ), 1 );
		label.SetStyles( $"font-size: 10px; font-weight: 700; letter-spacing: 0.5px; color: {Theme.TextLight.Hex};" );
		return row;
	}

	Widget CreateLocalRow( EditorUtility.Addons.LocalAddonEntry entry )
	{
		var row = new AddonRowWidget( _listCanvas, entry.IsMounted );
		var layout = row.Layout;

		var check = layout.Add( new Checkbox( row )
		{
			Value = entry.IsEnabled,
			Enabled = !_busy,
			FixedWidth = 20
		} );
		check.StateChanged += state => _ = ToggleLocalAsync( entry, state == CheckState.On );

		var info = layout.AddColumn( 1 );
		info.Spacing = 1;

		var titleRow = info.AddRow();
		titleRow.Spacing = 6;
		var titleLabel = titleRow.Add( new Label( entry.Title, row ) );
		titleLabel.SetStyles( $"font-weight: 600; color: {(entry.IsMounted ? Theme.Text : Theme.TextLight).Hex};" );

		if ( entry.IsMounted )
		{
			titleRow.Add( CreateBadge( "Local", Theme.Green, row ) );
		}

		if ( !string.Equals( entry.Type, "addon", StringComparison.OrdinalIgnoreCase ) )
		{
			titleRow.Add( CreateBadge( entry.Type, Theme.Blue, row ) );
		}

		if ( entry.IsEnabled && entry.WorkshopId != 0 )
		{
			titleRow.Add( CreateBadge( "Overrides WS", Theme.Yellow, row ) );
		}

		titleRow.AddStretchCell();

		var pathLabel = info.Add( new Label( entry.RootPath, row ) { ToolTip = entry.RootPath, HorizontalSizeMode = SizeMode.CanShrink } );
		pathLabel.SetStyles( $"font-size: 10px; color: {Theme.TextDisabled.Hex};" );

		if ( entry.IsMounted )
		{
			layout.Add( new IconButton( "refresh", () => _ = ReloadLocalAsync( entry ), row )
			{
				ToolTip = "Reload local addon from disk",
				FixedSize = 22,
				IconSize = 14,
				Background = Color.Transparent,
				Enabled = !_busy
			} );
		}

		layout.Add( new IconButton( "folder_open", () => EditorUtility.OpenFolder( entry.RootPath ), row )
		{
			ToolTip = "Open folder",
			FixedSize = 22,
			IconSize = 14,
			Background = Color.Transparent
		} );

		if ( entry.IsCustom )
		{
			layout.Add( new IconButton( "close", () => _ = RemoveLocalAsync( entry ), row )
			{
				ToolTip = "Remove custom local addon",
				FixedSize = 22,
				IconSize = 14,
				Background = Color.Transparent,
				Enabled = !_busy
			} );
		}

		return row;
	}

	Widget CreateWorkshopRow( EditorUtility.Addons.WorkshopAddonEntry entry )
	{
		var blocked = entry.IsCurrentProject || entry.IsOverriddenByLocal;
		var row = new AddonRowWidget( _listCanvas, entry.IsMounted && !blocked );
		var layout = row.Layout;

		var check = layout.Add( new Checkbox( row )
		{
			Value = entry.IsEnabled && !blocked,
			Enabled = !_busy && !blocked,
			FixedWidth = 20
		} );
		check.StateChanged += state => _ = ToggleWorkshopAsync( entry, state == CheckState.On );

		var info = layout.AddColumn( 1 );
		info.Spacing = 1;

		var titleRow = info.AddRow();
		titleRow.Spacing = 6;
		var titleLabel = titleRow.Add( new Label( entry.Title, row ) );
		var titleColor = blocked ? Theme.TextDisabled : entry.IsMounted ? Theme.Text : Theme.TextLight;
		titleLabel.SetStyles( $"font-weight: 600; color: {titleColor.Hex};" );

		if ( entry.IsCurrentProject )
		{
			titleRow.Add( CreateBadge( "Open Project", Theme.Blue, row ) );
		}
		else if ( entry.IsOverriddenByLocal )
		{
			titleRow.Add( CreateBadge( "Overridden by Local", Theme.Yellow, row ) );
		}
		else if ( entry.IsMounted )
		{
			titleRow.Add( CreateBadge( "Mounted", Theme.Blue, row ) );
		}

		titleRow.AddStretchCell();

		var subLabel = info.Add( new Label( $"{entry.Author} • #{entry.Id}", row ) { HorizontalSizeMode = SizeMode.CanShrink } );
		subLabel.SetStyles( $"font-size: 10px; color: {Theme.TextDisabled.Hex};" );

		layout.Add( new IconButton( "open_in_new", () => EditorUtility.OpenFolder( entry.WorkshopUrl ), row )
		{
			ToolTip = "View on Steam Workshop",
			FixedSize = 22,
			IconSize = 14,
			Background = Color.Transparent
		} );

		return row;
	}

	static Widget CreateBadge( string text, Color color, Widget parent )
	{
		var badge = new Label( text, parent );
		badge.SetStyles( $"font-size: 9px; font-weight: 700; padding: 1px 5px; border-radius: 3px; background-color: {color.WithAlpha( 0.2f ).Hex}; color: {color.Hex};" );
		return badge;
	}

	sealed class AddonRowWidget : Widget
	{
		readonly bool _active;

		public AddonRowWidget( Widget parent, bool active ) : base( parent )
		{
			_active = active;
			Layout = Layout.Row();
			Layout.Margin = new Sandbox.UI.Margin( 6, 5 );
			Layout.Spacing = 6;
			Layout.Alignment = TextFlag.LeftCenter;
		}

		protected override void OnPaint()
		{
			Paint.Antialiasing = true;
			Paint.ClearPen();
			var bg = _active ? Theme.ControlBackground.Lighten( 0.08f ) : Theme.ControlBackground.WithAlpha( 0.65f );
			if ( Paint.HasMouseOver ) bg = bg.Lighten( 0.1f );
			Paint.SetBrush( bg );
			Paint.DrawRect( LocalRect, Theme.ControlRadius );
		}
	}
}
