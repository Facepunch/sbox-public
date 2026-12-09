using Sandbox.UI;
using System.Linq;

namespace UITests.Controls;

/// <summary>
/// Exercises navigation and filtering across the browser controls using a game filesystem.
/// </summary>
[TestClass]
[DoNotParallelize]
public class FileBrowserTests
{
	/// <summary>
	/// Sorting from a menu or a heading uses the same order. Moving a heading also moves
	/// its cells and preserves the selected file.
	/// </summary>
	[TestMethod]
	public void SortAndReorderDetailsColumns()
	{
		ThreadSafe.MarkMainThread();
		var previous = UiTesting.DisableTextRendering();
		using var surface = new UISurface { Size = new Vector2( 800, 500 ), MouseInside = true };
		try
		{
			var grid = surface.Root.AddChild<FileGrid>();
			grid.Style.Set( "width: 800px; height: 420px;" );
			grid.View = FileViewMode.Details;
			var details = grid.Children.OfType<ColumnView>().Single();
			grid.GetDetails = ( path, folder ) => (folder ? null : path == "file2.txt" ? 100 : 20, null);
			grid.SetEntries( ["subfolder"], ["file10.txt", "file2.txt"] );
			grid.SelectedFile = "file10.txt";
			void Frame() { for ( int i = 0; i < 4; i++ ) UiTesting.Frame( surface ); }
			string[] Paths() => details.Rows.Descendants.Where( x => x.HasClass( "filetile" ) ).OrderBy( x => x.Box.Rect.Top ).Select( x => x.Tooltip ).ToArray();
			Frame();
			CollectionAssert.AreEqual( new[] { "subfolder", "file2.txt", "file10.txt" }, Paths() );

			grid.DispatchEventImmediate( new MousePanelEvent( "onrightclick", grid, "mouseright" ) );
			var menu = surface.Root.Descendants.OfType<Menu>().Single( m => m.Text == "Sort by" );
			menu.FindOption( "Size" ).Activate();
			Frame();
			CollectionAssert.AreEqual( new[] { "subfolder", "file10.txt", "file2.txt" }, Paths() );
			var size = details.Descendants.OfType<TableHeader>().Single( h => h.Sort == "Size" );
			size.DispatchEventImmediate( new MousePanelEvent( "onclick", size, "mouseleft" ) );
			Frame();
			Assert.IsTrue( grid.SortDescending );
			CollectionAssert.AreEqual( new[] { "subfolder", "file2.txt", "file10.txt" }, Paths() );

			var name = details.Descendants.OfType<TableHeader>().Single( h => h.Sort == "Name" );
			surface.MouseMoved( size.Box.Rect.Center );
			Frame();
			surface.Input.AddMouseButton( NativeEngine.ButtonCode.MouseLeft, true, default );
			Frame();
			surface.MouseMoved( size.Box.Rect.Center - new Vector2( 12, 0 ) );
			Frame();
			surface.MouseMoved( name.Box.Rect.Center );
			Frame();
			surface.Input.AddMouseButton( NativeEngine.ButtonCode.MouseLeft, false, default );
			Frame();
			Assert.AreSame( size, name.Parent.GetChild( 0 ) );
			var selected = details.Rows.Descendants.Single( x => x.HasClass( "selected" ) );
			Assert.AreEqual( "file10.txt", selected.Tooltip );
			Assert.AreEqual( 20L.FormatBytes(), selected.GetChild( 0 ).Descendants.OfType<Label>().Single().Text );
			grid.View = FileViewMode.MediumIcons;
			grid.View = FileViewMode.Details;
			Frame();
			Assert.AreSame( size, name.Parent.GetChild( 0 ) );
		}
		finally
		{
			TextBlock.ui_rendertext = previous;
		}
	}

	/// <summary>
	/// Category headings occupy their own rows, including after a partial row of tiles.
	/// Changing group or viewport width keeps the selected item.
	/// </summary>
	[TestMethod]
	public void TitledGroupsReflowAndRetainSelection()
	{
		ThreadSafe.MarkMainThread();
		var previous = UiTesting.DisableTextRendering();
		using var surface = new UISurface { Size = new Vector2( 800, 500 ) };
		try
		{
			var grid = surface.Root.AddChild<FileGrid>();
			grid.Style.Set( "width: 600px; height: 360px; flex-grow: 0;" );
			grid.GetGroupTitle = ( path, folder ) => path.StartsWith( "prop" ) ? "Props" : "Vehicles";
			grid.SetEntries( [], ["prop2", "car", "prop1"] );
			grid.SelectedFile = "car";
			grid.Grouping = FileGrouping.Custom;
			void Frame() { for ( int i = 0; i < 4; i++ ) UiTesting.Frame( surface ); }
			Frame();
			var groups = grid.Children.OfType<GroupedTileView>().Single();
			var heads = groups.Descendants.OfType<Label>().Where( l => l.HasClass( "group-title" ) ).ToArray();
			CollectionAssert.AreEqual( new[] { "Props", "Vehicles" }, heads.Select( l => l.Text ).ToArray() );
			var props = groups.Descendants.Single( p => p.Tooltip == "prop2" );
			Assert.IsTrue( props.Box.Rect.Bottom <= heads[1].Box.Rect.Top );
			Assert.IsTrue( heads[0].Box.Rect.Width > props.Box.Rect.Width * 2 );
			grid.Style.Width = 112;
			Frame();
			var first = groups.Descendants.Single( p => p.Tooltip == "prop1" );
			Assert.IsTrue( first.Box.Rect.Top < props.Box.Rect.Top, $"Grid {grid.Box.Rect}, viewport {groups.Box.Rect}, columns {groups.Columns}, tiles {first.Box.Rect} and {props.Box.Rect}" );
			grid.Grouping = FileGrouping.None;
			Frame();
			Assert.IsTrue( grid.Descendants.Single( p => p.Tooltip == "car" ).HasClass( "selected" ) );
		}
		finally
		{
			TextBlock.ui_rendertext = previous;
		}
	}

	/// <summary>
	/// Every icon size centers short and truncated names under their pictures on a single line.
	/// </summary>
	[TestMethod]
	public void IconViewsCenterTheFilenameUnderThePicture()
	{
		ThreadSafe.MarkMainThread();
		var renderText = UiTesting.DisableTextRendering();
		using var surface = new UISurface { Size = new Vector2( 800, 500 ) };
		try
		{
			var grid = surface.Root.AddChild<FileGrid>();
			grid.Style.Set( "width: 640px; height: 300px;" );
			grid.SetEntries( ["fpxr"], ["a_very_long_filename_that_needs_to_wrap.txt"] );
			foreach ( var view in new[] { FileViewMode.MediumIcons, FileViewMode.LargeIcons, FileViewMode.ExtraLargeIcons } )
			{
				grid.View = view;
				var pane = grid.Children.OfType<VirtualGrid>().Single();
				pane.Style.Set( "width: 640px; height: 280px;" );
				for ( int i = 0; i < 4; i++ ) UiTesting.Frame( surface );
				var tiles = grid.Descendants.Where( panel => panel.HasClass( "filetile" ) ).ToArray();
				Assert.AreEqual( 2, tiles.Length );
				foreach ( var tile in tiles )
				{
					var picture = tile.Children.Single( panel => panel.HasClass( "picture" ) );
					var name = tile.Children.OfType<Label>().Single( panel => panel.HasClass( "filename" ) );
					Assert.AreEqual( tile.Box.Rect.Center.x, picture.Box.Rect.Center.x, 1f );
					Assert.AreEqual( picture.Box.Rect.Center.x, name.Box.Rect.Center.x, 1f );
					Assert.AreEqual( TextAlign.Center, name.ComputedStyle.TextAlign );
					Assert.AreEqual( 1, name._textBlock.LineCount );
					Assert.AreEqual( TextOverflow.Ellipsis, name.ComputedStyle.TextOverflow );
					Assert.IsTrue( name.Box.Rect.Top >= picture.Box.Rect.Bottom );
				}
			}
		}
		finally
		{
			TextBlock.ui_rendertext = renderText;
		}
	}

	/// <summary>
	/// Identical paths in different roots have independent contents and navigation history.
	/// </summary>
	[TestMethod]
	public void HistoryRemembersWhichRootOwnsTheFolder()
	{
		ThreadSafe.MarkMainThread();
		var firstFiles = Sandbox.FileSystem.CreateMemoryFileSystem();
		var secondFiles = Sandbox.FileSystem.CreateMemoryFileSystem();
		firstFiles.CreateDirectory( "shared" );
		secondFiles.CreateDirectory( "shared" );
		secondFiles.WriteAllText( "shared/test.txt", "hello" );
		var first = new FileSystemBrowserSource( firstFiles, "First" );
		var second = new FileSystemBrowserSource( secondFiles, "Second" );
		var browser = new FileBrowser();
		try
		{
			browser.SetSources( first, second );
			browser.Tree.SelectFolder( first, "shared" );
			browser.Tree.SelectFolder( second, "shared" );
			Assert.AreSame( second, browser.Source );
			Assert.AreEqual( 1, browser.Grid.Children.OfType<VirtualGrid>().Single().ItemCount );
			Assert.AreEqual( 5L, browser.Grid.GetDetails( "shared/test.txt", false ).Size );
			Assert.IsNotNull( browser.Grid.GetDetails( "shared/test.txt", false ).Modified );
			var back = browser.Navigation.Descendants.OfType<Button>().First( b => b.Tooltip == "Back" );
			back.DispatchEventImmediate( new MousePanelEvent( "onclick", back, "mouseleft" ) );
			Assert.AreSame( first, browser.Source );
			Assert.AreSame( first, browser.Tree.SelectedSource );
			Assert.AreEqual( "shared", browser.Navigation.Folder );
			Assert.AreEqual( 0, browser.Grid.Children.OfType<VirtualGrid>().Single().ItemCount );
		}
		finally
		{
			browser.Delete( true );
		}
	}

	/// <summary>
	/// The scrollable viewport receives the wheel before the outer file grid does.
	/// Switching views from there or from the menu must keep the selected file.
	/// </summary>
	[TestMethod]
	public void ChangeFileViewsFromTheScrollablePane()
	{
		ThreadSafe.MarkMainThread();
		var renderText = UiTesting.DisableTextRendering();
		using var surface = new UISurface { Size = new Vector2( 800, 400 ) };
		var grid = surface.Root.AddChild<FileGrid>();
		try
		{
			grid.Style.Set( "width: 800px; height: 400px;" );
			grid.SetEntries( [], Enumerable.Range( 0, 150 ).Select( i => $"file{i}.txt" ) );
			grid.SelectedFile = "file0.txt";
			var reads = 0;
			grid.GetDetails = ( path, folder ) =>
			{
				reads++;
				return (1024, new System.DateTime( 2026, 11, 30 ));
			};
			UiTesting.Frame( surface );
			Assert.AreEqual( 0, reads );
			var pane = grid.Children.OfType<VirtualGrid>().Single();
			surface.System.Input.AddMouseWheel( Vector2.Zero, KeyboardModifiers.None );
			pane.OnMouseWheel( new Vector2( 0, 1 ) );
			Assert.AreEqual( FileViewMode.MediumIcons, grid.View );
			surface.System.Input.AddMouseWheel( Vector2.Zero, KeyboardModifiers.Ctrl );
			pane.OnMouseWheel( new Vector2( 0, -1 ) );
			Assert.AreEqual( FileViewMode.LargeIcons, grid.View );
			grid.Children.OfType<VirtualGrid>().Single().OnMouseWheel( new Vector2( 0, 1 ) );
			Assert.AreEqual( FileViewMode.MediumIcons, grid.View );

			grid.DispatchEventImmediate( new MousePanelEvent( "onrightclick", grid, "mouseright" ) );
			var views = surface.Root.Descendants.OfType<Menu>().Single( m => m.Text == "View" );
			Assert.IsTrue( views.FindOption( "Medium icons" ).Checked );
			views.FindOption( "Details" ).Activate();
			Assert.AreEqual( FileViewMode.Details, grid.View );
			grid.Descendants.OfType<ColumnView>().Single().Rows.Style.Set( "width: 800px; height: 300px;" );
			for ( int i = 0; i < 3; i++ ) UiTesting.Frame( surface );
			Assert.IsTrue( reads > 0 && reads < 150, $"Read metadata for {reads} of 150 entries." );
			var tile = grid.Descendants.Single( panel => panel.Tooltip == "file0.txt" );
			Assert.IsTrue( tile.HasClass( "selected" ) );
			Assert.IsTrue( tile.Descendants.OfType<Label>().Any( l => l.Text == "TXT file" ) );

			for ( int i = 1; i <= 8; i++ )
			{
				grid.OnButtonTyped( new ButtonEvent( i.ToString(), true, 0, KeyboardModifiers.Ctrl | KeyboardModifiers.Shift ) );
				Assert.AreEqual( (FileViewMode)(i - 1), grid.View );
			}
			Assert.AreEqual( "file0.txt", grid.SelectedFile );
		}
		finally
		{
			grid.Delete( true );
			TextBlock.ui_rendertext = renderText;
		}
	}

	/// <summary>
	/// Selecting folders from the tree or history must leave the picked file alone.
	/// </summary>
	[TestMethod]
	public void NavigationKeepsThePickedFile()
	{
		ThreadSafe.MarkMainThread();
		var files = Sandbox.FileSystem.CreateMemoryFileSystem();
		files.CreateDirectory( "textures/cookies" );
		files.CreateDirectory( "water" );
		var browser = new FileBrowser { Source = new FileSystemBrowserSource( files ) };
		try
		{
			var picked = 0;
			browser.OnFilePicked = _ => picked++;
			browser.Grid.SelectedFile = "textures/cookies/ring.png";
			browser.Tree.SelectFolder( "textures/cookies" );
			Assert.AreEqual( "textures/cookies", browser.Navigation.Folder );

			browser.Navigation.Navigate( "water" );
			var back = browser.Navigation.Descendants.OfType<Button>().First( b => b.Tooltip == "Back" );
			back.DispatchEventImmediate( new MousePanelEvent( "onclick", back, "mouseleft" ) );
			Assert.AreEqual( "textures/cookies", browser.Navigation.Folder );
			Assert.AreEqual( "textures/cookies/ring.png", browser.Grid.SelectedFile );
			Assert.AreEqual( 0, picked );

			browser.Source = null;
			Assert.AreEqual( "", browser.Navigation.Folder );
			Assert.IsNull( browser.Grid.SelectedFile );
		}
		finally
		{
			browser.Delete( true );
		}
	}

	/// <summary>
	/// Recursive results keep their root-relative paths and respect both the text and extension.
	/// </summary>
	[TestMethod]
	public void SearchIncludesNestedFiles()
	{
		ThreadSafe.MarkMainThread();
		var files = Sandbox.FileSystem.CreateMemoryFileSystem();
		files.CreateDirectory( "textures/a" );
		files.WriteAllText( "textures/a/ring.png", "" );
		files.WriteAllText( "textures/a/ring.jpg", "" );
		files.WriteAllText( "textures/a/tile.png", "" );
		var source = new FileSystemBrowserSource( files );
		CollectionAssert.Contains( source.GetFiles( "textures", true ).ToList(), "textures/a/ring.png" );

		var browser = new FileBrowser { Source = source };
		try
		{
			browser.Navigation.Navigate( "textures" );
			browser.Navigation.SetExtensions( "png", "jpg" );
			browser.Navigation.Descendants.OfType<TextEntry>().First().Text = "RING";
			browser.Navigation.Descendants.OfType<DropDown>().Single().Value = ".png";
			browser.Refresh();
			Assert.AreEqual( 1, browser.Grid.Children.OfType<VirtualGrid>().Single().ItemCount );
		}
		finally
		{
			browser.Delete( true );
		}
	}

	/// <summary>
	/// A click moves the highlight. Double-click and Enter activate the current entry.
	/// </summary>
	[TestMethod]
	public void SelectionAndActivationAreIndependent()
	{
		ThreadSafe.MarkMainThread();
		var renderText = TextBlock.ui_rendertext;
		TextBlock.ui_rendertext = false;
		var root = new RootPanel { PanelBounds = new Rect( 0, 0, 400, 300 ) };
		try
		{
			var grid = root.AddChild<FileGrid>();
			grid.Style.Set( "width: 400px; height: 300px;" );
			grid.Children.OfType<VirtualGrid>().Single().Style.Set( "width: 400px; height: 300px;" );
			grid.SetEntries( ["subfolder"], ["image.png"] );

			string opened = null;
			string picked = null;
			grid.OnFolderOpened = path => opened = path;
			grid.OnFilePicked = path => picked = path;
			root.Layout();
			root.Layout();

			var file = grid.Descendants.Single( panel => panel.Tooltip == "image.png" );
			file.DispatchEventImmediate( new MousePanelEvent( "onclick", file, "mouseleft" ) );
			var folder = grid.Descendants.Single( panel => panel.Tooltip == "subfolder" );
			folder.DispatchEventImmediate( new MousePanelEvent( "onclick", folder, "mouseleft" ) );

			Assert.AreEqual( "image.png", picked );
			Assert.AreEqual( "image.png", grid.SelectedFile );
			Assert.IsFalse( file.HasClass( "selected" ) );
			Assert.IsTrue( folder.HasClass( "selected" ) );
			Assert.IsNull( opened );
			folder.DispatchEventImmediate( new MousePanelEvent( "ondoubleclick", folder, "mouseleft" ) );
			Assert.AreEqual( "subfolder", opened );

			string activated = null;
			grid.OnFileActivated = path => activated = path;
			grid.OnButtonTyped( new ButtonEvent( "right", true, 0, default ) );
			Assert.IsTrue( file.HasClass( "selected" ) );
			Assert.IsNull( activated );
			grid.OnButtonTyped( new ButtonEvent( "enter", true, 0, default ) );
			Assert.AreEqual( "image.png", activated );
		}
		finally
		{
			root.Delete( true );
			TextBlock.ui_rendertext = renderText;
		}
	}

	/// <summary>
	/// A wheel gesture holds the pointed-at texel still, dragging moves it with the mouse,
	/// and double-clicking restores the initial framing.
	/// </summary>
	[TestMethod]
	public void PreviewMouseNavigation()
	{
		ThreadSafe.MarkMainThread();
		var renderText = UiTesting.DisableTextRendering();
		using var surface = new UISurface { Size = new Vector2( 1000, 700 ), DpiScale = 1.5f, MouseInside = true };
		var preview = surface.Root.AddChild<TexturePreview>();
		try
		{
			var canvas = preview.Descendants.OfType<TexturePreview.PreviewCanvas>().Single();
			preview.Style.Set( "width: 500px; height: 340px; flex-direction: column;" );
			canvas.Style.Set( "width: 500px; height: 300px; pointer-events: all;" );
			// This test tier has no GPU. Supply the dimensions a loaded texture would report.
			var size = new Vector2( 512, 256 );
			canvas.SetImageSize( size );
			void Frame()
			{
				for ( var i = 0; i < 4; i++ ) UiTesting.Frame( surface );
			}
			Frame();
			var point = new Vector2( 150, 80 );
			var anchor = canvas.CanvasToScreen( point );
			surface.MouseMoved( canvas.Box.Rect.Position + anchor );
			Frame();
			surface.Input.AddMouseWheel( new Vector2( 0, 1 ), default );
			Frame();
			Assert.IsTrue( canvas.ViewMax.x - canvas.ViewMin.x < size.x );
			Assert.IsTrue( preview.Zoom > 0 );
			Assert.IsTrue( (anchor - canvas.CanvasToScreen( point )).Length < 0.01f );

			foreach ( var button in new[] { NativeEngine.ButtonCode.MouseLeft, NativeEngine.ButtonCode.MouseMiddle } )
			{
				surface.Input.AddMouseButton( button, true, default );
				Frame();
				anchor += new Vector2( 30, 20 );
				surface.MouseMoved( canvas.Box.Rect.Position + anchor );
				Frame();
				surface.Input.AddMouseButton( button, false, default );
				Frame();
				Assert.IsTrue( (anchor - canvas.CanvasToScreen( point )).Length < 0.01f );
				Assert.IsFalse( canvas.IsPanning );
			}

			surface.SetDoubleClick( MouseButtons.Left );
			Frame();
			Assert.AreEqual( 0f, preview.Zoom );
			Assert.AreEqual( Vector2.Zero, canvas.ViewMin );
			Assert.AreEqual( size, canvas.ViewMax );
		}
		finally
		{
			preview.Delete( true );
			TextBlock.ui_rendertext = renderText;
		}
	}
}
