using SelectionSetEntry = Sandbox.SelectionSetsSystem.SelectionSetEntry;

namespace Editor;

[Dock( "Editor", "Selection Sets", "select_all" )]
public sealed class SelectionSetsDock : Widget
{
	private enum SetEnabledState
	{
		Enabled,
		Disabled,
		Mixed
	}

	private readonly List<SelectionSetEntry> _sets = new();
	private readonly HashSet<SelectionSetEntry> _collapsed = [];
	private SceneEditorSession _session;
	private Layout _header;
	private Layout _subHeader;

	private SelectionSetListView _setList;
	private AddButton _createButton;

	private SelectionSetEntry _selectedSet;
	private readonly Dictionary<SelectionSetEntry, SetRowStats> _rowStats = new();
	private bool _dataDirty = true;
	private bool _viewDirty = true;

	private sealed class SetRowStats
	{
		public List<GameObject> Objects { get; set; } = [];
		public bool HasChildren { get; set; }
		public int EnabledCount { get; set; }
		public SetEnabledState State { get; set; }
	}

	public SelectionSetsDock( Widget parent ) : base( parent )
	{
		Layout = Layout.Column();
		BuildUi();
		RefreshDataForActiveSession( forceReload: true );
		ApplyPendingDataChanges();
		RefreshView();
	}

	private void BuildUi()
	{
		Layout.Clear( true );
		_header = Layout.AddColumn();
		_subHeader = _header.AddRow();
		_subHeader.Spacing = 2;
		_subHeader.Margin = new Sandbox.UI.Margin( 0, 2 );
		_subHeader.Alignment = TextFlag.LeftCenter;

		_createButton = _subHeader.Add( new AddButton( "add" ) );
		_createButton.ToolTip = "New Selection Set";
		_createButton.MouseLeftPress = OpenCreateSetDialog;
		_subHeader.Add( new Widget( this ) { FixedWidth = 28 } );
		_subHeader.Add( new Label( "Set", this ), 1 );
		_subHeader.Add( new Label( "Enabled", this ) { FixedWidth = 58, Alignment = TextFlag.RightCenter } );
		_subHeader.Add( new Label( "Objects", this ) { FixedWidth = 58, Alignment = TextFlag.RightCenter } );
		_subHeader.Add( new Widget( this ) { FixedWidth = 14 } );

		_setList = Layout.Add( new SelectionSetListView( this, this ), 1 );
		_setList.ItemSize = new Vector2( 0, Theme.RowHeight );
		_setList.ItemSpacing = 0;
		_setList.Margin = 0;
		_setList.MultiSelect = false;
		_setList.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.ControlBackground );
			Paint.DrawRect( _setList.LocalRect, Theme.ControlRadius );
			return false;
		};
		_setList.ItemSelected = item =>
		{
			_selectedSet = item as SelectionSetEntry;
		};
		_setList.ItemContextMenu = OpenSetContextMenu;
		_setList.BodyContextMenu = OpenBodyContextMenu;
		_setList.ItemPaint = PaintSetItem;
		_setList.ItemDrag = TryStartSetDrag;
	}

	[EditorEvent.Frame]
	private void Frame()
	{
		if ( !Visible )
			return;

		RefreshDataForActiveSession();

		if ( _session is not null && !_dataDirty && SetContentHash( sceneStateHash ??= SceneStateHash, 0.2f ) )
		{
			_dataDirty = true;
		}

		ApplyPendingDataChanges();

		if ( _viewDirty )
		{
			RefreshView();
		}
	}

	private void RefreshDataForActiveSession( bool forceReload = false )
	{
		var active = SceneEditorSession.Active;
		if ( !forceReload && ReferenceEquals( _session, active ) )
			return;

		_session = active;
		_sets.Clear();
		_collapsed.Clear();
		_rowStats.Clear();
		_selectedSet = null;

		if ( _session is null )
		{
			UpdateButtonStates();
			_viewDirty = true;
			return;
		}

		var loaded = LoadSceneSets();

		foreach ( var loadedSet in loaded )
		{
			if ( loadedSet is null || string.IsNullOrWhiteSpace( loadedSet.Name ) )
				continue;

			var set = CloneSet( loadedSet );
			set.Depth = Math.Clamp( set.Depth, 0, _sets.Count == 0 ? 0 : _sets[^1].Depth + 1 );
			_sets.Add( set );
		}

		UpdateButtonStates();
		_dataDirty = true;
	}

	private void ApplyPendingDataChanges()
	{
		if ( !_dataDirty )
			return;

		_dataDirty = false;
		var changed = PruneInvalidObjects();
		changed |= RebuildRowStats();

		if ( changed )
		{
			SaveSets();
		}

		_viewDirty = true;
	}

	private void RefreshAfterChange()
	{
		_dataDirty = true;
		ApplyPendingDataChanges();
		if ( _viewDirty )
		{
			RefreshView();
		}
	}

	private bool RebuildRowStats()
	{
		var changed = false;
		_rowStats.Clear();
		var directory = _session?.Scene?.Directory;
		if ( directory is null ) return false;

		// Each row includes its descendants, but only direct membership is saved.
		var members = new HashSet<Guid>();
		for ( int i = 0; i < _sets.Count; i++ )
		{
			var set = _sets[i];
			var stats = new SetRowStats();
			var end = SubtreeEnd( i );
			stats.HasChildren = end > i + 1;
			members.Clear();
			for ( int j = i; j < end; j++ )
			{
				foreach ( var id in _sets[j].ObjectIds )
				{
					if ( !members.Add( id ) ) continue;
					var obj = directory.FindByGuid( id ) as GameObject;
					if ( !obj.IsValid() ) continue;
					stats.Objects.Add( obj );
					if ( obj.Enabled ) stats.EnabledCount++;
				}
			}

			if ( stats.Objects.Count > 0 )
			{
				var enabled = stats.EnabledCount == stats.Objects.Count;
				changed |= set.Enabled != enabled;
				set.Enabled = enabled;
			}

			stats.State = set.Enabled ? SetEnabledState.Enabled
				: stats.EnabledCount == 0 ? SetEnabledState.Disabled : SetEnabledState.Mixed;
			_rowStats[set] = stats;
		}
		return changed;
	}

	private SetRowStats GetRowStats( SelectionSetEntry set ) => _rowStats[set];

	// Made once: passing the method itself would make a delegate each call
	Func<int> sceneStateHash;

	private int SceneStateHash()
	{
		var scene = _session?.Scene;
		var directory = scene?.Directory;
		var hash = HashCode.Combine( _session, _sets.Count, _selectedSet );

		if ( directory is null )
			return hash;

		foreach ( var set in _sets )
		{
			hash = HashCode.Combine( hash, set.Name, set.ObjectIds.Count );

			foreach ( var id in set.ObjectIds )
			{
				var gameObject = directory.FindByGuid( id ) as GameObject;
				var isValid = gameObject.IsValid();
				hash = HashCode.Combine( hash, id, isValid, isValid ? gameObject.Enabled : false );
			}
		}

		return hash;
	}

	private void SaveSets()
	{
		if ( _session is null )
			return;

		var data = GetSelectionSetsData();
		if ( data is null )
			return;

		data.SelectionSets = _sets.Select( CloneSet ).ToList();
		_session.HasUnsavedChanges = true;
	}

	private List<SelectionSetEntry> LoadSceneSets()
	{
		return GetSelectionSetsData( createIfMissing: false )?.SelectionSets ?? [];
	}

	private SelectionSetsSystem.SelectionSetsData GetSelectionSetsData( bool createIfMissing = true )
	{
		var system = _session?.Scene?.GetSystem<SelectionSetsSystem>();
		if ( system is null )
			return null;

		if ( system.Data is null && createIfMissing )
		{
			system.Data = new SelectionSetsSystem.SelectionSetsData();
		}

		return system.Data;
	}

	private static SelectionSetEntry CloneSet( SelectionSetEntry set )
	{
		return new SelectionSetEntry
		{
			Name = set.Name ?? string.Empty,
			Depth = set.Depth,
			ObjectIds = set.ObjectIds?.Distinct().ToList() ?? [],
			Enabled = set.Enabled
		};
	}

	private void OpenCreateSetDialog()
	{
		if ( _session is null )
			return;

		Dialog.AskString( CreateSetFromSelection, "Name:", okay: "Create", title: "Create Selection Set" );
	}

	private void OpenBodyContextMenu()
	{
		var menu = new ContextMenu( this );
		menu.AddOption( "New Selection Set", "add", OpenCreateSetDialog );
		menu.OpenAtCursor();
	}

	private void OpenSetContextMenu( object item )
	{
		if ( item is not SelectionSetEntry set )
			return;

		_selectedSet = set;
		var enabledState = GetRowStats( set ).State;
		var (toggleLabel, toggleIcon) = GetToggleActionPresentation( enabledState );

		var menu = new ContextMenu( this );
		menu.AddOption( "Rename", "edit", () => BeginRenameSet( set ), "editor.rename" );
		menu.AddOption( "Select Set", "ads_click", () => SelectSetObjects( set ) );
		menu.AddOption( toggleLabel, toggleIcon, () => ToggleSetEnabled( set ) );
		menu.AddSeparator();
		menu.AddOption( "Add Selected Objects", "add_link", () => AddSelectedObjects( set ) );
		menu.AddOption( "Remove Selected Objects", "link_off", () => RemoveSelectedObjects( set ) );
		menu.AddSeparator();
		menu.AddOption( "Delete Set", "delete", () => DeleteSet( set ) );
		menu.OpenAtCursor();
	}

	[Shortcut( "editor.rename", "F2" )]
	public void RenameSelectionSet()
	{
		if ( _selectedSet is null )
			return;

		BeginRenameSet( _selectedSet );
	}

	private void BeginRenameSet( SelectionSetEntry set )
	{
		if ( set is null )
			return;

		_setList.BeginRename( set, name => RenameSetTo( set, name ) );
	}

	private void RenameSetTo( SelectionSetEntry set, string requestedName )
	{
		if ( set is null )
			return;

		var name = requestedName?.Trim();
		if ( string.IsNullOrWhiteSpace( name ) )
			return;

		if ( _sets.Any( x => !ReferenceEquals( x, set ) && x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ) )
		{
			name = GetUniqueName( name, set );
		}

		if ( set.Name.Equals( name, StringComparison.Ordinal ) )
			return;

		set.Name = name;
		SaveSets();
		RefreshAfterChange();
	}

	private void CreateSetFromSelection( string requestedName )
	{
		if ( _session is null )
			return;

		var name = requestedName?.Trim();
		if ( string.IsNullOrWhiteSpace( name ) )
		{
			name = GetNextDefaultName();
		}
		else if ( _sets.Any( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ) )
		{
			name = GetUniqueName( name );
		}

		var set = new SelectionSetEntry { Name = name };
		foreach ( var id in GetCurrentSelectionIds() )
		{
			set.ObjectIds.Add( id );
		}

		_sets.Add( set );
		_selectedSet = set;

		SaveSets();
		RefreshAfterChange();
	}

	private void DeleteSet( SelectionSetEntry set = null )
	{
		set ??= _selectedSet;
		if ( set is null )
			return;

		var index = _sets.IndexOf( set );
		if ( index < 0 ) return;
		var end = SubtreeEnd( index );
		for ( var i = index + 1; i < end; i++ )
			_sets[i].Depth--;

		_collapsed.Remove( set );
		_sets.RemoveAt( index );
		if ( ReferenceEquals( _selectedSet, set ) )
		{
			_selectedSet = null;
		}

		SaveSets();
		RefreshAfterChange();
	}

	private void AddSelectedObjects( SelectionSetEntry set = null )
	{
		set ??= _selectedSet;
		if ( set is null )
			return;

		var ids = GetCurrentSelectionIds();
		ids.ExceptWith( set.ObjectIds );
		if ( ids.Count == 0 ) return;

		if ( GetRowStats( set ).State == SetEnabledState.Disabled )
			SetObjectsEnabled( EditorScene.Selection.OfType<GameObject>().Where( go => ids.Contains( go.Id ) ).ToList(), false );

		set.ObjectIds.AddRange( ids );
		SaveSets();
		RefreshAfterChange();
	}

	private void RemoveSelectedObjects( SelectionSetEntry set = null )
	{
		set ??= _selectedSet;
		if ( set is null )
			return;

		var selectedIds = GetCurrentSelectionIds();
		if ( selectedIds.Count == 0 )
			return;

		var before = set.ObjectIds.Count;
		set.ObjectIds.RemoveAll( selectedIds.Contains );
		if ( set.ObjectIds.Count == before )
			return;

		SaveSets();
		RefreshAfterChange();
	}

	private void SelectSetObjects( SelectionSetEntry set )
	{
		if ( set is null || _session is null )
			return;

		_selectedSet = set;
		var objects = GetRowStats( set ).Objects;
		using ( _session.UndoScope( $"Select Set: {set.Name}" ).Push() )
		{
			EditorScene.Selection.Clear();

			foreach ( var gameObject in objects )
			{
				EditorScene.Selection.Add( gameObject );
			}
		}
	}

	private void ToggleSetEnabled( SelectionSetEntry set )
	{
		if ( set is null )
			return;

		var index = _sets.IndexOf( set );
		if ( index < 0 ) return;

		var stats = GetRowStats( set );
		var enabled = stats.State != SetEnabledState.Enabled;
		// Empty descendants have no objects from which to infer their new state.
		var end = SubtreeEnd( index );
		for ( var i = index; i < end; i++ )
			_sets[i].Enabled = enabled;

		SetObjectsEnabled( stats.Objects, enabled );
		SaveSets();
		RefreshAfterChange();
	}

	private bool TryStartSetDrag( object item )
	{
		if ( item is not SelectionSetEntry set )
			return false;

		var drag = new Drag( _setList );
		drag.Data.Object = new SelectionSetDragData( set );
		drag.Execute();
		return true;
	}

	private int SubtreeEnd( int index )
	{
		var end = index + 1;
		while ( end < _sets.Count && _sets[end].Depth > _sets[index].Depth ) end++;
		return end;
	}

	private enum DropPosition { Before, Inside, After }

	private void MoveSet( SelectionSetEntry dragged, SelectionSetEntry target, DropPosition position )
	{
		var start = _sets.IndexOf( dragged );
		var destination = _sets.IndexOf( target );
		if ( start < 0 || destination < 0 ) return;
		var end = SubtreeEnd( start );
		if ( destination >= start && destination < end ) return;

		var branch = _sets.GetRange( start, end - start );
		_sets.RemoveRange( start, branch.Count );
		destination = _sets.IndexOf( target );
		if ( position != DropPosition.Before ) destination = SubtreeEnd( destination );

		var depth = target.Depth;
		if ( position == DropPosition.Inside )
		{
			depth++;
			_collapsed.Remove( target );
		}

		var delta = depth - dragged.Depth;
		foreach ( var row in branch ) row.Depth += delta;
		_sets.InsertRange( destination, branch );
		_selectedSet = dragged;
		SaveSets();
		RefreshAfterChange();
	}

	private void SetObjectsEnabled( List<GameObject> objects, bool enabled )
	{
		if ( objects.Count == 0 )
			return;

		var actionName = enabled ? "Enable Selection Set Objects" : "Disable Selection Set Objects";
		using ( _session.UndoScope( actionName ).WithGameObjectChanges( objects, GameObjectUndoFlags.Properties ).Push() )
		{
			foreach ( var gameObject in objects )
			{
				gameObject.Enabled = enabled;
			}
		}
	}

	private HashSet<Guid> GetCurrentSelectionIds()
	{
		var ids = new HashSet<Guid>();
		var selection = EditorScene.Selection;
		if ( selection is null )
			return ids;

		foreach ( var gameObject in selection.OfType<GameObject>() )
		{
			if ( !gameObject.IsValid() )
				continue;

			ids.Add( gameObject.Id );
		}

		return ids;
	}

	private IEnumerable<SelectionSetEntry> VisibleSets()
	{
		for ( var i = 0; i < _sets.Count; )
		{
			var set = _sets[i];
			yield return set;
			i = _collapsed.Contains( set ) ? SubtreeEnd( i ) : i + 1;
		}
	}

	private bool PruneInvalidObjects()
	{
		if ( _session?.Scene?.Directory is null || _sets.Count == 0 )
			return false;

		var changed = false;
		foreach ( var set in _sets )
		{
			var validIds = set.ObjectIds
				.Where( id => (_session.Scene.Directory.FindByGuid( id ) as GameObject).IsValid() )
				.Distinct()
				.ToList();

			if ( validIds.Count == set.ObjectIds.Count )
				continue;

			set.ObjectIds = validIds;
			changed = true;
		}

		return changed;
	}

	private void RefreshView()
	{
		_viewDirty = false;
		var visible = VisibleSets().ToList();
		_setList.SetItems( visible );

		if ( _selectedSet is not null && visible.Contains( _selectedSet ) )
		{
			_setList.SelectItem( _selectedSet, skipEvents: true );
		}

		_setList.Update();
	}

	private void UpdateButtonStates()
	{
		_createButton.Enabled = _session is not null;
	}

	private void PaintSetItem( VirtualWidget item )
	{
		if ( item.Object is not SelectionSetEntry set )
			return;

		var isEven = item.Row % 2 == 0;
		var isHovered = item.Hovered;
		var selected = item.Selected || item.Pressed || item.Dragging;
		var stats = GetRowStats( set );
		var enabledState = stats.State;
		var enabled = enabledState == SetEnabledState.Enabled;
		var mixed = enabledState == SetEnabledState.Mixed;
		var opacity = enabledState == SetEnabledState.Disabled ? 0.6f : 1.0f;

		var fullSpanRect = item.Rect;
		fullSpanRect.Left = 0;
		fullSpanRect.Right = _setList.Width;

		Paint.ClearPen();
		if ( selected )
		{
			Paint.SetBrush( Theme.SelectedBackground );
			Paint.DrawRect( fullSpanRect );
		}
		else if ( isHovered )
		{
			Paint.SetBrush( Theme.SelectedBackground.WithAlpha( 0.25f ) );
			Paint.DrawRect( fullSpanRect );
		}
		else if ( isEven )
		{
			Paint.SetBrush( Theme.SurfaceLightBackground.WithAlpha( 0.1f ) );
			Paint.DrawRect( fullSpanRect );
		}

		var nameRect = GetNameColumnRect( item.Rect, set );
		var enabledCountRect = GetEnabledCountColumnRect( item.Rect );
		var objectRect = GetObjectCountColumnRect( item.Rect );
		var toggleRect = GetToggleButtonRect( item );
		var selectRect = GetSelectButtonRect( item );

		if ( _setList.TryGetDropPreview( set, out var position ) )
		{
			var dropRect = item.Rect;
			dropRect.Left = 0;
			dropRect.Right = _setList.Width;
			if ( position != DropPosition.Inside )
			{
				dropRect.Top = position == DropPosition.After ? dropRect.Bottom - 1 : dropRect.Top - 1;
				dropRect.Height = 2;
			}

			Paint.ClearPen();
			Paint.SetBrush( position == DropPosition.Inside ? Theme.Blue.WithAlpha( 0.3f ) : Theme.Blue );
			Paint.DrawRect( dropRect, 2 );
		}

		var textAlpha = enabled
			? (selected ? 1.0f : 0.85f)
			: mixed
				? (selected ? 0.9f : 0.75f)
				: (selected ? 0.7f : 0.5f);
		Paint.SetPen( Theme.TextControl.WithAlpha( textAlpha * opacity ) );
		if ( stats.HasChildren )
			Paint.DrawIcon( GetArrowRect( item.Rect, set ), _collapsed.Contains( set ) ? "chevron_right" : "expand_more", 14, TextFlag.Center );
		Paint.DrawText( nameRect, set.Name, TextFlag.LeftCenter | TextFlag.SingleLine );

		Paint.SetPen( Theme.TextControl.WithAlpha( (selected ? 0.95f : 0.65f) * opacity ) );
		Paint.DrawText( enabledCountRect, stats.EnabledCount.ToString(), TextFlag.RightCenter | TextFlag.SingleLine );
		Paint.SetPen( Theme.TextControl.WithAlpha( (selected ? 0.95f : 0.65f) * opacity ) );
		Paint.DrawText( objectRect, stats.Objects.Count.ToString(), TextFlag.RightCenter | TextFlag.SingleLine );

		var iconAlpha = selected ? 0.95f : 0.75f;
		var (toggleIcon, toggleColor) = GetToggleIconPresentation( enabledState );
		Paint.SetPen( toggleColor.WithAlpha( iconAlpha * opacity ) );
		Paint.DrawIcon( toggleRect, toggleIcon, 14, TextFlag.Center );
		Paint.SetPen( Theme.TextControl.WithAlpha( iconAlpha * opacity ) );
		Paint.DrawIcon( selectRect, "ads_click", 14, TextFlag.Center );
	}

	private static Rect GetActionsColumnRect( Rect rowRect )
	{
		var rect = rowRect.Shrink( 6, 0, 10, 0 );
		rect.Right = rect.Left + 48;
		return rect;
	}

	private static Rect GetToggleButtonRect( VirtualWidget item )
	{
		var actionsRect = GetActionsColumnRect( item.Rect );
		var y = actionsRect.Top + (actionsRect.Height - 16) * 0.5f;
		return new Rect( actionsRect.Left, y, 16, 16 );
	}

	private static Rect GetSelectButtonRect( VirtualWidget item )
	{
		var toggleRect = GetToggleButtonRect( item );
		return new Rect( toggleRect.Right + 4, toggleRect.Top, 16, 16 );
	}

	private static Rect GetEnabledCountColumnRect( Rect rowRect )
	{
		var rect = rowRect.Shrink( 6, 0, 14, 0 );
		rect.Left = rect.Right - 58 - 58 - 6;
		rect.Right = rect.Left + 58;
		return rect;
	}

	private static Rect GetObjectCountColumnRect( Rect rowRect )
	{
		var rect = rowRect.Shrink( 6, 0, 14, 0 );
		rect.Left = rect.Right - 58;
		return rect;
	}

	private static Rect GetArrowRect( Rect rowRect, SelectionSetEntry set )
	{
		var rect = GetNameColumnRect( rowRect, set );
		return new Rect( rect.Left - 16, rect.Top, 16, rect.Height );
	}

	private static Rect GetNameColumnRect( Rect rowRect, SelectionSetEntry set )
	{
		var rect = rowRect.Shrink( 6, 0, 14, 0 );
		rect.Left += 48 + 8 + 16 * (set.Depth + 1);
		rect.Right -= 58 + 6 + 58 + 8;
		return rect;
	}

	private static (string Label, string Icon) GetToggleActionPresentation( SetEnabledState state )
	{
		return state switch
		{
			SetEnabledState.Enabled => ("Disable Set", "visibility_off"),
			SetEnabledState.Mixed => ("Enable All In Set", "select_all"),
			_ => ("Enable Set", "visibility")
		};
	}

	private static (string Icon, Color Color) GetToggleIconPresentation( SetEnabledState state )
	{
		return state switch
		{
			SetEnabledState.Enabled => ("visibility", Theme.TextControl),
			SetEnabledState.Mixed => ("indeterminate_check_box", Theme.TextControl),
			_ => ("visibility_off", Theme.TextControl)
		};
	}

	private string GetNextDefaultName()
	{
		var index = 1;
		while ( true )
		{
			var name = $"Selection Set {index}";
			if ( !_sets.Any( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ) )
				return name;

			index++;
		}
	}

	private string GetUniqueName( string baseName, SelectionSetEntry except = null )
	{
		var index = 2;
		while ( true )
		{
			var name = $"{baseName} ({index})";
			if ( !_sets.Any( x => !ReferenceEquals( x, except ) && x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ) )
				return name;

			index++;
		}
	}

	private sealed class SelectionSetDragData
	{
		public SelectionSetEntry Set { get; }

		public SelectionSetDragData( SelectionSetEntry set )
		{
			Set = set;
		}
	}

	private sealed class AddButton : Widget
	{
		public string Icon;

		public AddButton( string icon ) : base( null )
		{
			Icon = icon;
			Cursor = CursorShape.Finger;
			FixedHeight = Theme.RowHeight;
		}

		protected override Vector2 SizeHint()
		{
			return new Vector2( Theme.RowHeight );
		}

		protected override void OnPaint()
		{
			Paint.ClearBrush();
			Paint.ClearPen();

			var color = Enabled ? Theme.ControlBackground : Theme.SurfaceBackground;
			if ( Enabled && Paint.HasMouseOver )
			{
				color = color.Lighten( 0.1f );
			}

			Paint.SetBrush( color );
			Paint.DrawRect( LocalRect, Theme.ControlRadius );

			Paint.ClearBrush();
			Paint.SetPen( Theme.Primary );
			Paint.DrawIcon( LocalRect, Icon, 14, TextFlag.Center );
		}
	}

	private sealed class SelectionSetListView : ListView
	{
		private readonly SelectionSetsDock _dock;
		private PopupWidget _renamePopup;
		private SelectionSetEntry _dropPreviewSet;
		private DropPosition _dropPosition;

		public SelectionSetListView( SelectionSetsDock dock, Widget parent ) : base( parent )
		{
			_dock = dock;
		}

		public void BeginRename( SelectionSetEntry set, Action<string> onRename )
		{
			if ( set is null || onRename is null )
				return;

			Rebuild();

			var item = ItemLayouts.FirstOrDefault( x => ReferenceEquals( x.Object, set ) );
			if ( item is null )
				return;

			_renamePopup?.Close();
			_renamePopup = new PopupWidget( this );
			_renamePopup.Layout = Layout.Column();

			var rect = GetNameColumnRect( item.Rect, set );
			_renamePopup.Position = ToScreen( rect.TopLeft );
			_renamePopup.Width = rect.Width;
			_renamePopup.Height = rect.Height;

			var lineEdit = _renamePopup.Layout.Add( new LineEdit() );
			lineEdit.Text = set.Name ?? string.Empty;

			void CompleteRename()
			{
				if ( _renamePopup?.Visible ?? false )
				{
					onRename( lineEdit.Text );
					_renamePopup.Close();
				}
			}

			_renamePopup.OnLostFocus += CompleteRename;
			lineEdit.ReturnPressed += CompleteRename;
			lineEdit.SelectAll();
			lineEdit.Focus();

			_renamePopup.Show();
		}

		protected override bool OnItemPressed( VirtualWidget pressedItem, MouseEvent e )
		{
			if ( pressedItem.Object is not SelectionSetEntry set )
				return true;

			if ( _dock.GetRowStats( set ).HasChildren && GetArrowRect( pressedItem.Rect, set ).IsInside( e.LocalPosition ) )
			{
				if ( !_dock._collapsed.Add( set ) ) _dock._collapsed.Remove( set );
				_dock.RefreshView();
				return false;
			}

			if ( GetToggleButtonRect( pressedItem ).IsInside( e.LocalPosition ) )
			{
				_dock.ToggleSetEnabled( set );
				return false;
			}

			if ( GetSelectButtonRect( pressedItem ).IsInside( e.LocalPosition ) )
			{
				_dock.SelectSetObjects( set );
				return false;
			}

			return true;
		}

		public bool TryGetDropPreview( SelectionSetEntry set, out DropPosition position )
		{
			position = _dropPosition;
			return ReferenceEquals( _dropPreviewSet, set );
		}

		private void SetDropPreview( SelectionSetEntry set, DropPosition position )
		{
			if ( ReferenceEquals( _dropPreviewSet, set ) && _dropPosition == position )
				return;

			_dropPreviewSet = set;
			_dropPosition = position;
			Update();
		}

		private void ClearDropPreview()
		{
			if ( _dropPreviewSet is null )
				return;

			_dropPreviewSet = null;
			_dropPosition = default;
			Update();
		}

		private static DropPosition PositionFor( DragEvent ev, VirtualWidget item )
		{
			var y = ev.LocalPosition.y - item.Rect.Top;
			if ( y < item.Rect.Height * 0.25f ) return DropPosition.Before;
			if ( y > item.Rect.Height * 0.75f ) return DropPosition.After;
			return DropPosition.Inside;
		}

		protected override void OnDragHoverItem( DragEvent ev, VirtualWidget item )
		{
			base.OnDragHoverItem( ev, item );

			var dragData = ev.Data.OfType<SelectionSetDragData>().FirstOrDefault();
			if ( dragData?.Set is not SelectionSetEntry draggedSet )
			{
				ClearDropPreview();
				return;
			}

			if ( item.Object is not SelectionSetEntry targetSet || ReferenceEquals( draggedSet, targetSet ) )
			{
				ClearDropPreview();
				return;
			}

			SetDropPreview( targetSet, PositionFor( ev, item ) );
			ev.Action = DropAction.Move;
		}

		protected override void OnDropOnItem( DragEvent ev, VirtualWidget item )
		{
			var dragData = ev.Data.OfType<SelectionSetDragData>().FirstOrDefault();
			if ( dragData?.Set is not SelectionSetEntry draggedSet )
				return;

			if ( item.Object is not SelectionSetEntry targetSet )
				return;

			var position = PositionFor( ev, item );
			_dock.MoveSet( draggedSet, targetSet, position );
			ClearDropPreview();
			ev.Action = DropAction.Move;
		}

		public override void OnDragLeave()
		{
			ClearDropPreview();
			base.OnDragLeave();
		}
	}
}

