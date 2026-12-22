namespace Editor;

[Dock( "Editor", "Inspector", "manage_search", DockArea.Right )]
public class Inspector : Widget, IDockContent
{
	Layout Editor;
	Layout ToolbarRow;
	InspectorToolbar Toolbar;

	public bool IsLocked = false;
	public string CurrentTime => System.DateTime.Now.ToString();

	private InspectorWidget _currentInspector;

	public Inspector( Widget parent ) : base( parent )
	{
		Layout = Layout.Column();

		ToolbarRow = Layout.AddRow();
		Toolbar = ToolbarRow.Add( new InspectorToolbar( this ) );

		Editor = Layout.AddRow( 1 );
		Layout.AddStretchCell();

		EditorUtility.OnInspect += StartInspecting;
	}

	Widget IDockContent.TabRowWidget => Toolbar;

	void IDockContent.TakeTabRowWidget()
	{
		ToolbarRow.Add( Toolbar );
		Toolbar.Visible = true;
	}

	protected override void OnPaint()
	{
		if ( _currentInspector is not null ) return;

		EmptyNote.Paint( LocalRect, _nothingToEdit ? "Nothing to edit on this" : "Nothing selected" );
	}

	bool _nothingToEdit;

	/// <summary>
	/// What's selected has no properties, such as a face of a mesh.
	/// </summary>
	void SetNothingToEdit( bool nothing )
	{
		_nothingToEdit = nothing;
		Update();
	}

	private void StartInspecting( EditorUtility.OnInspectArgs args )
	{
		if ( !StartInspecting( args.Object, true ) )
		{
			args.Cancel = true;
		}
	}

	private bool StartInspecting( object obj, bool addToHistory = true )
	{
		if ( IsLocked ) return true;
		if ( Editor is null ) return true;

		using var sx = SuspendUpdates.For( this );

		SerializedObject so = obj?.GetSerialized();

		if ( obj is Array array )
		{
			if ( array.Length == 0 )
			{
				SetNothingToEdit( false );
				return true;
			}

			if ( array.Length == 1 )
			{
				so = array.GetValue( 0 )?.GetSerialized();
			}
			else
			{
				var mo = new MultiSerializedObject();

				for ( int i = 0; i < array.Length; i++ )
				{
					var val = array?.GetValue( i );
					if ( val is null ) continue;
					mo.Add( val.GetSerialized() );
				}

				mo.Rebuild();
				so = mo;
			}
		}

		if ( !so.IsValid() )
		{
			if ( _currentInspector.IsValid() && !_currentInspector.CloseInspector( obj ) )
				return false;

			Editor.Clear( true );
			_currentInspector = null;
			Update();
			return true;
		}

		if ( IsAlreadyInspectingObject( so ) ) return true;

		// The current inspector may not want to be closed, maybe changes are unsaved.
		if ( _currentInspector != null && !_currentInspector.CloseInspector( obj ) )
		{
			return false;
		}

		Editor.Clear( true );

		_currentInspector = InspectorWidget.Create( so );

		if ( _currentInspector.IsValid() )
		{
			Editor.Add( _currentInspector, 1 );
		}
		else
		{
			// Try CanEdit still..
			// todo: Everything that should be an inspector should be an InspectorWidget
			var customeditor = CanEditAttribute.CreateEditorForObject( obj );

			if ( customeditor.IsValid() )
			{
				Editor.Add( customeditor, 1 );
			}
			else
			{
				try
				{
					var sheet = new ControlSheet();
					sheet.IncludePropertyNames = true;
					sheet.AddObject( so );

					var scroller = new ScrollArea( this );
					scroller.Canvas = new Widget();
					scroller.Canvas.Layout = Layout.Column();
					scroller.Canvas.VerticalSizeMode = SizeMode.CanGrow;
					scroller.Canvas.HorizontalSizeMode = SizeMode.Flexible;

					scroller.Canvas.Layout.Add( sheet );
					scroller.Canvas.Layout.AddStretchCell();

					var empty = scroller.Canvas.Children.All( x => x.Hidden ) && !scroller.Canvas.GetDescendants<ControlSheetRow>().Any();
					SetNothingToEdit( empty );

					if ( empty ) scroller.Destroy();
					else Editor.Add( scroller );
				}
				catch { }

			}
		}

		if ( addToHistory )
		{
			// Clear everything in our forward
			while ( ObjectHistory.Count > HistoryPlace + 1 )
				ObjectHistory.RemoveAt( ObjectHistory.Count - 1 );

			// Add to history
			ObjectHistory.Add( new HistoryReference( obj ) );
			HistoryPlace = ObjectHistory.Count - 1;

			// limit history size
			if ( ObjectHistory.Count > 100 )
			{
				ObjectHistory.RemoveAt( 0 );
				HistoryPlace--;
			}
		}

		// keep buttons updates
		UpdateBackForward();

		return true;
	}

	public override void OnDestroyed()
	{
		base.OnDestroyed();

		EditorUtility.OnInspect -= StartInspecting;
		if ( Toolbar.IsValid() ) Toolbar.Destroy();
	}

	protected override void OnMousePress( MouseEvent e )
	{
		if ( e.Button == MouseButtons.Back && GoBack() )
		{
			e.Accepted = true;
			return;
		}

		if ( e.Button == MouseButtons.Forward && GoForward() )
		{
			e.Accepted = true;
			return;
		}

		base.OnMousePress( e );
	}

	public bool GoBack()
	{
		HistoryPlace = HistoryPlace.Clamp( 0, ObjectHistory.Count );

		while ( HistoryPlace > 0 )
		{
			HistoryPlace--;

			if ( JumpToHistory() )
			{
				UpdateBackForward();
				return true;
			}
			else
			{
				ObjectHistory.RemoveAt( HistoryPlace );
			}
		}

		UpdateBackForward();
		return false;
	}

	public bool GoForward()
	{
		HistoryPlace = HistoryPlace.Clamp( 0, ObjectHistory.Count );

		while ( HistoryPlace < ObjectHistory.Count - 1 )
		{
			HistoryPlace++;

			if ( JumpToHistory() )
			{
				UpdateBackForward();
				return true;
			}
			else
			{
				ObjectHistory.RemoveAt( HistoryPlace );
				HistoryPlace--;
			}
		}

		UpdateBackForward();
		return false;
	}

	private bool JumpToHistory()
	{
		var entry = ObjectHistory[HistoryPlace];
		if ( !entry.TryGetTarget( out var target ) )
		{
			return false;
		}

		StartInspecting( target, false );
		return true;
	}

	public void ToggleLock()
	{
		IsLocked = !IsLocked;
		Toolbar?.UpdateLock( IsLocked );
		if ( !IsLocked )
		{
			// Update selection when unlocking
			var selection = SceneEditorSession.Active?.Selection;
			if ( selection is not null && selection.Count > 0 )
			{
				StartInspecting( EditorUtility.InspectorObject );
			}
		}
	}

	void UpdateBackForward()
	{
		Toolbar.UpdateBackForward( HistoryPlace > 0, HistoryPlace < ObjectHistory.Count() - 1 );
	}

	[EditorEvent.Frame]
	public void Frame()
	{
		if ( _currentInspector.IsValid() )
		{
			if ( !_currentInspector.SerializedObject.IsValid() )
			{
				_currentInspector.Destroy();
				return;
			}
		}
	}

	private bool IsAlreadyInspectingObject( SerializedObject newObj )
	{
		if ( _currentInspector is null || _currentInspector.SerializedObject is null )
		{
			return false;
		}

		var oldTargets = _currentInspector.SerializedObject.Targets.ToHashSet();
		if ( oldTargets.Count != newObj.Targets.Count() ) return false;

		foreach ( var newTarget in newObj.Targets )
		{
			if ( !oldTargets.Contains( newTarget ) )
			{
				return false;
			}
		}

		return true;
	}

	public int HistoryPlace = 0;
	public List<HistoryReference> ObjectHistory = new();

	// Often we're inspecting local arrays of targets, so we store WeakReferences to the actual contents
	// to avoid ending up with dangling or invalid references after GC. This wraps that so we don't have to think about it.
	public struct HistoryReference
	{
		List<WeakReference<object>> _objects = new List<WeakReference<object>>();

		public HistoryReference( object obj )
		{
			if ( obj is Array array )
			{
				foreach ( var element in array )
				{
					_objects.Add( new WeakReference<object>( element ) );
				}

				return;
			}

			_objects.Add( new WeakReference<object>( obj ) );
		}

		public bool TryGetTarget( out object target )
		{
			var list = new List<object>();
			foreach ( var item in _objects )
			{
				if ( item.TryGetTarget( out var element ) )
				{
					// skip stuff that's no longer valid
					if ( !((element as IValid)?.IsValid() ?? true) )
						continue;

					list.Add( element );
				}
			}

			target = list.ToArray();
			return list.Any();
		}
	}
}

public class InspectorToolbar : Widget
{
	Inspector Inspector;

	IconButton Back;
	IconButton Forward;

	IconButton Lock;

	public InspectorToolbar( Inspector parent ) : base( parent )
	{
		Inspector = parent;
		Layout = Layout.Row();
		Layout.Margin = new Sandbox.UI.Margin( 4, 2 );
		Layout.Spacing = 2;
		Layout.AddStretchCell( 1 );

		Back = Layout.Add( new IconButton( "arrow_back", () => Inspector.GoBack() ) { ToolTip = "Back" } );
		Back.IconSize = 16;
		Back.Background = Color.Transparent;

		Forward = Layout.Add( new IconButton( "arrow_forward", () => Inspector.GoForward() ) { ToolTip = "Forward" } );
		Forward.IconSize = 16;
		Forward.Background = Color.Transparent;

		Lock = Layout.Add( new IconButton( "lock_open", () => Inspector.ToggleLock() ) );
		Lock.IconSize = 14;
		Lock.Background = Color.Transparent;
		Lock.ForegroundActive = Theme.Yellow;
		Lock.BackgroundActive = Theme.ButtonBackground;

		UpdateBackForward( false, false );
		UpdateLock( Inspector.IsLocked );
	}

	public void UpdateBackForward( bool back, bool forward )
	{
		Back.Enabled = back;
		Forward.Enabled = forward;
	}

	public void UpdateLock( bool locked )
	{
		Lock.Icon = locked ? "lock" : "lock_open";
		Lock.IsActive = locked;
		Lock.ToolTip = locked ? "Locked to this, whatever's selected" : "Lock to this, whatever's selected";
	}
}
