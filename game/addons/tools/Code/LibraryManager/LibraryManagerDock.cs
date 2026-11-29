namespace Editor.LibraryManager;

[Dock( "Editor", "Library Manager", "extension" )]
public class LibraryManagerDock : Widget
{
	SegmentedControl PageSelect;
	LibraryList ListLocal;
	LibraryList ListGlobal;
	Widget GlobalControls;

	internal Action<string> OnValueChanged;

	public LibraryManagerDock( Widget parent ) : base( parent )
	{
		Layout = Layout.Column();
		Layout.Margin = 4;
		Layout.Spacing = 4;

		FocusMode = FocusMode.TabOrClickOrWheel;
	}

	void Rebuild()
	{
		Layout.Clear( true );

		{
			var rowWidget = Layout.Add( new Widget( this ) );
			rowWidget.VerticalSizeMode = SizeMode.CanShrink;
			rowWidget.OnPaintOverride = () =>
			{
				Paint.SetBrushAndPen( Theme.SidebarBackground, Color.Transparent, 0 );
				Paint.DrawRect( rowWidget.LocalRect, 4 );
				return false;
			};
			var row = rowWidget.Layout = Layout.Row();
			row.Margin = 4;
			row.Spacing = 8;

			var textEdit = row.Add( new LineEdit( this ) { FixedHeight = Theme.RowHeight, PlaceholderText = "⌕  Search", ToolTip = "Search" } );
			textEdit.TextChanged += ( txt ) =>
			{
				OnValueChanged?.Invoke( txt );
			};
			textEdit.SetStyles( "background-color: #000; max-width: 200px;" );

			row.AddStretchCell();

			PageSelect = row.Add( new SegmentedControl( this ) );
			PageSelect.AddOption( "Browse", "language" );
			PageSelect.AddOption( "Installed", "folder" );
			PageSelect.HorizontalSizeMode = SizeMode.Flexible;
			PageSelect.OnSelectedChanged = _ =>
			{
				RebuildGlobalControls();

				// Make the appropriate list visible and re-select the highlighted library so it updates the LibraryDetail
				var index = PageSelect.SelectedIndex;
				if ( ListGlobal is not null )
				{
					ListGlobal.Visible = index == 0;
					if ( ListGlobal.Visible )
					{
						ListGlobal.OnLibrarySelected?.Invoke( ListGlobal.SelectedLibrary );
					}
				}
				if ( ListLocal is not null )
				{
					ListLocal.Visible = index == 1;
					if ( ListLocal.Visible )
					{
						ListLocal.OnLibrarySelected?.Invoke( ListLocal.SelectedLibrary );
					}
				}
			};

			row.AddStretchCell();

			row.Add( new Button( "Open Folder", this ) { Icon = "folder", ToolTip = "Open Library Folder", Clicked = () => EditorUtility.OpenFolder( FileSystem.Libraries.GetFullPath( "/" ) ) } );
		}

		{
			var splitter = Layout.Add( new Splitter( this ) );
			splitter.IsHorizontal = true;

			var listWidget = new Widget( this );
			listWidget.Layout = Layout.Column();
			splitter.AddWidget( listWidget );
			splitter.SetStretch( 0, 10 );

			var content = new Widget( this );
			content.Layout = Layout.Row();
			content.MinimumWidth = 300;
			content.Width = 400;
			splitter.AddWidget( content );
			splitter.SetStretch( 1, 4 );

			GlobalControls = new Widget();
			GlobalControls.Layout = Layout.Row();
			GlobalControls.Layout.Spacing = 4;
			GlobalControls.ContentMargins = new Sandbox.UI.Margin( 0, 0, 0, 4 );
			listWidget.Layout.Add( GlobalControls );

			RebuildGlobalControls();

			// Global and Local library lists
			{
				ListGlobal = new LibraryList( this )
				{
					ShowAvailable = true,
					OnLibrarySelected = ( library ) =>
					{
						content.Layout.Clear( true );
						content.Layout.Add( new LibraryDetail( library ) );
					}
				};
				ListGlobal.OnListLoaded += () =>
				{
					RebuildGlobalControls();
				};

				listWidget.Layout.Add( ListGlobal );
				if ( PageSelect.SelectedIndex != 0 )
				{
					ListGlobal.Visible = false;
				}

				ListLocal = new LibraryList( this )
				{
					ShowInstalled = true,
					OnLibrarySelected = ( library ) =>
					{
						content.Layout.Clear( true );
						content.Layout.Add( new LibraryDetail( library ) );
					}
				};
				listWidget.Layout.Add( ListLocal );
				if ( PageSelect.SelectedIndex != 1 )
				{
					ListLocal.Visible = false;
				}
			}

			// Filter the results when we search
			OnValueChanged = ( val ) =>
			{
				if ( ListGlobal.Visible )
				{
					ListGlobal.Filter = val;
				}
				if ( ListLocal.Visible )
				{
					ListLocal.Filter = val;
				}
			};
		}
	}

	void RebuildGlobalControls()
	{
		GlobalControls.Layout.Clear( true );

		// Only build the controls if we're on the global page
		if ( PageSelect.SelectedIndex != 0 || ListGlobal?.LastResult?.Facets is null )
		{
			return;
		}

		var parts = ListGlobal.Query.Split( ' ' ).Select( x => x.Split( ':' ) );
		var facetTags = parts.Where( x => x.Length > 1 )
			.GroupBy( x => x[0] ) // avoid duplicates
			.ToDictionary( g => g.Key, g => g.First()[1] );

		// Sort Order
		{
			var sortEntries = new List<Package.Facet.Entry>();
			foreach ( var order in ListGlobal.LastResult.Orders )
			{
				sortEntries.Add( new Package.Facet.Entry( order.Name, order.Title, order.Icon, 0, [] ) );
			}
			var sortFacet = new Package.Facet( "sort", "Sort By", sortEntries.ToArray() );
		}
	}

	void UpdateGlobalQuery()
	{
		if ( ListGlobal is null ) return;

		var query = "";
		query = query.Trim();

		ListGlobal.Query = query;
	}

	[EditorEvent.Frame]
	public void Frame()
	{
		if ( SetContentHash( contentHash ??= ContentHash, 0.5f ) )
		{
			Rebuild();
		}
	}

	// Made once: passing the method itself would make a delegate each call
	Func<int> contentHash;

	int ContentHash() => HashCode.Combine( 0 );

}
