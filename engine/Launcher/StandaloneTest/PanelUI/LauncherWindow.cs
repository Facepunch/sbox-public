using Project = Sandbox.ProjectDocument;
using Sandbox.Services;
using System.Text.Json;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Sandbox.LauncherUI;

/// <summary>
/// The launcher, as panels. A sidebar carries the brand, the page navigation and the utility
/// links; the main column is the current page - projects or samples - with platform news in
/// a rail on the right.
/// </summary>
class LauncherWindow : Panel
{
	readonly Editor.PanelWindow Window;
	readonly ProjectCatalog ProjectList;
	readonly string samplesPath = Path.GetFullPath( "samples" ) + Path.DirectorySeparatorChar;
	List<Project> samples;

	Panel content;
	Panel projectsPanel;
	Sandbox.UI.Label countLabel;

	enum Page { Projects, Samples }
	enum SortMethod { Date, Name, Org }

	Page page = Page.Projects;
	SortMethod sort = SortMethod.Date;
	string filter = "";
	Button sortButton;

	readonly Dictionary<Page, Panel> navItems = new();

	// Load stagger - every section label and row fades in, in turn
	int animIndex;

	// The first project in the list as currently filtered and sorted - what Enter opens
	Project topHit;

	TextEntry searchBox;
	bool searchFocused;

	// Projects with an editor open, and the row showing each project - see WatchRunningEditorsAsync
	HashSet<string> runningProjects = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, Process> launchingProjects = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<Panel, string> rowProjects = new();

	public LauncherWindow( Editor.PanelWindow window )
	{
		Window = window;
		ProjectList = new ProjectCatalog( DesktopApplication.Current.Config );

		AddClass( "editor-window" );
		SetClass( "style-light", LauncherPreferences.LightTheme );
		StyleSheet.Load( "/styles/editor.scss" );
		StyleSheet.Load( "/styles/launcher.scss" );

		AddBackdrop();
		BuildSidebar();

		var main = this.AddChild<Panel>();
		main.AddClass( "main" );

		BuildTitleBar( main );

		content = main.AddChild<Panel>();
		content.AddClass( "content" );

		ShowHome();

		// Dropping a .sbproj - or a folder holding one - adds it, same as the Add button.
		// While the drag hovers we answer whether we'd take it - the cursor shows it, and
		// the window lights up
		AddEventListener( "ondrop", e =>
		{
			if ( e is not DropEvent drop ) return;

			var accept = drop.Files.Any( CouldBeProject );
			SetClass( "dropping", accept && !drop.IsDrop );

			if ( !accept ) return;

			drop.Action = DropAction.Copy;

			if ( !drop.IsDrop ) return;

			foreach ( var file in drop.Files )
				AddProjectFromPath( file );
		} );

		AddEventListener( "ondragleave", e =>
		{
			if ( e is DropEvent ) SetClass( "dropping", false );
		} );

		_ = WatchRunningEditorsAsync();
	}

	/// <summary>
	/// Keep an eye on which projects have an editor open and mark their rows. The processes
	/// themselves are the source, so editors the launcher didn't start still light up.
	/// </summary>
	async Task WatchRunningEditorsAsync()
	{
		while ( this.IsValid() )
		{
			var running = await Task.RunInThreadAsync( RunningEditors.Scan );
			var stateChanged = !running.SetEquals( runningProjects );

			foreach ( var (path, process) in launchingProjects.ToArray() )
			{
				var finished = false;

				try
				{
					finished = process.HasExited || running.Contains( path );
				}
				catch ( InvalidOperationException )
				{
					finished = true;
				}

				if ( !finished ) continue;

				process.Dispose();
				launchingProjects.Remove( path );
				stateChanged = true;
			}

			runningProjects = running;
			if ( stateChanged ) UpdateProjectRows();

			await Task.Delay( 500 );
		}
	}

	void UpdateProjectRows()
	{
		foreach ( var (row, path) in rowProjects )
		{
			if ( !row.IsValid() ) continue;

			row.SetClass( "running", runningProjects.Contains( path ) );
			row.SetClass( "launching", launchingProjects.ContainsKey( path ) );
		}
	}

	Panel backdrop;

	/// <summary>
	/// The background - the latest news artwork once it arrives, softened so the UI stays
	/// readable. The window's ground colour shows until then.
	/// </summary>
	void AddBackdrop()
	{
		backdrop = this.AddChild<Panel>();
		backdrop.AddClass( "backdrop" );
	}

	//
	// Sidebar - brand, navigation, resources, settings
	//

	void BuildSidebar()
	{
		var sidebar = this.AddChild<Panel>();
		sidebar.AddClass( "sidebar window-drag" );

		BuildLockup( sidebar );

		navItems[Page.Projects] = NavItem( sidebar, "Projects", "sports_esports", () => SetPage( Page.Projects ) );
		navItems[Page.Samples] = NavItem( sidebar, "Samples", "school", () => SetPage( Page.Samples ) );

		SetNavActive();

		var resources = sidebar.AddChild<Panel>();
		resources.AddClass( "sectionlabel" );
		resources.Add.Label( "RESOURCES", "text" );
		resources.AddChild<Panel>().AddClass( "rule" );

		LinkItem( sidebar, "Documentation", "menu_book", "https://sbox.game/dev/doc/" );
		LinkItem( sidebar, PublicCatalogClient.WebsiteTitle, "public", PublicCatalogClient.WebsiteUrl );
		LinkItem( sidebar, "API Reference", "data_object", $"{PublicCatalogClient.WebsiteUrl}/api" );
		NavItem( sidebar, "Panel Gallery", "widgets", LaunchPanelGallery );

		var gameFolder = Environment.CurrentDirectory;
		LinkItem( sidebar, "Engine Folder", "folder", gameFolder );
		LinkItem( sidebar, "Logs", "receipt_long", $"{gameFolder}/logs" );

		sidebar.AddChild<Panel>().AddClass( "grow" );

		BuildCloseToggle( sidebar );

		sidebar.Add.Label( $"Version {DesktopApplication.Current.Version}", "version" );
	}

	/// <summary>
	/// The brand mark shown above the launcher navigation.
	/// </summary>
	void BuildLockup( Panel sidebar )
	{
		var lockup = sidebar.AddChild<Panel>();
		lockup.AddClass( "lockup" );

		var brand = lockup.AddChild<Panel>();
		brand.AddClass( "brand" );

		var marque = brand.AddChild<Panel>();
		marque.AddClass( "marque" );
		marque.Add.Label( "s&" );

	}

	Panel NavItem( Panel sidebar, string title, string icon, Action onClick )
	{
		var item = sidebar.Add.Panel( "navitem window-nodrag" );
		item.AddEventListener( "onclick", onClick );
		Stagger( item );

		item.Add.Icon( icon, "icon" );
		item.Add.Label( title, "label" );

		return item;
	}

	void LinkItem( Panel sidebar, string title, string icon, string target )
	{
		var item = sidebar.Add.Panel( "navitem window-nodrag" );
		item.AddEventListener( "onclick", () => LauncherCatalog.Open( target ) );
		Stagger( item );

		item.Add.Icon( icon, "icon" );
		item.Add.Label( title, "label" );
		item.Add.Panel( "grow" );
		item.Add.Icon( "open_in_new", "icon external" );
	}

	void SetPage( Page newPage )
	{
		if ( page == newPage ) return;

		page = newPage;
		filter = "";
		ProjectList.Refresh();
		samples = null;
		SetNavActive();
		ShowHome();
	}

	void SetNavActive()
	{
		foreach ( var (navPage, item) in navItems )
		{
			item.SetClass( "active", navPage == page );
		}
	}

	void BuildCloseToggle( Panel parent )
	{
		var toggle = parent.AddChild<SwitchControl>();
		toggle.AddClass( "window-nodrag" );

		toggle.Label = "Close On Launch";
		toggle.Value = LauncherPreferences.CloseOnLaunch;

		toggle.OnValueChanged = value =>
		{
			LauncherPreferences.CloseOnLaunch = value;
			LauncherPreferences.Save();
		};
	}

	//
	// Title bar - window controls only
	//

	void BuildTitleBar( Panel main )
	{
		var bar = main.AddChild<Panel>();
		bar.AddClass( "titlebar window-drag" );

		themeButton = WindowButton( bar, LauncherPreferences.LightTheme ? "dark_mode" : "light_mode", null, ToggleTheme );

		WindowButton( bar, "remove", null, Window.Minimize );

		if ( Window.CanMaximize )
			WindowButton( bar, "crop_square", null, Window.ToggleMaximized );

		if ( Window.CanClose )
			WindowButton( bar, "close", "close", Window.RequestClose );
	}

	/// <summary>
	/// Keep the search box ready for keyboard input.
	/// </summary>
	public override void Tick()
	{
		// The box is ready to type into the moment the window is up. Focusing can't happen in
		// the constructor - the panels aren't attached to the window's UI system yet
		if ( !searchFocused && searchBox.IsValid() )
		{
			searchFocused = true;
			searchBox.Focus();
		}
	}

	Button themeButton;

	/// <summary>
	/// Swap between the dark and light themes - a class on the root, so the styles re-resolve
	/// in place.
	/// </summary>
	void ToggleTheme()
	{
		LauncherPreferences.LightTheme = !LauncherPreferences.LightTheme;
		LauncherPreferences.Save();

		SetClass( "style-light", LauncherPreferences.LightTheme );
		themeButton.Icon = LauncherPreferences.LightTheme ? "dark_mode" : "light_mode";
	}

	Button WindowButton( Panel bar, string icon, string className, Action onClick )
	{
		var button = bar.AddChild( new Button( null, icon, "windowbutton window-nodrag", onClick ) );
		if ( className is not null ) button.AddClass( className );
		return button;
	}

	//
	// The current page - header and the project list
	//

	void ShowHome()
	{
		content.DeleteChildren( true );
		animIndex = 0;

		var header = content.AddChild<Panel>();
		header.AddClass( "header" );

		header.Add.Label( page == Page.Samples ? "Samples" : "Projects", "pagetitle" );
		countLabel = header.Add.Label( "", "count" );

		header.AddChild<Panel>().AddClass( "grow" );

		var search = header.AddChild<TextEntry>();
		search.AddClass( "searchbox" );
		search.Placeholder = "Search";
		search.Icon = "search";
		search.IconPanel.AddClass( "searchicon" );
		search.OnTextEdited = value => { filter = value ?? ""; RefreshProjects(); };
		search.Text = filter;
		search.CaretPosition = search.TextLength;

		var clear = search.Add.Icon( "close", "clearbutton" );
		clear.AddEventListener( "onclick", () =>
		{
			search.Text = string.Empty;
			search.OnValueChanged();
		} );

		// The keyboard path is the fastest path - typing filters, Enter opens the top hit
		search.AddEventListener( "onsubmit", () => { if ( topHit is not null ) OpenProject( topHit ); } );
		searchBox = search;
		searchFocused = false;

		sortButton = header.AddChild( new Button( null, SortIcon(), "iconbutton", OpenSortMenu ) );

		header.AddChild( new Button( "Add", "folder_open", "flatbutton", () => _ = AddExistingProjectAsync() ) );
		header.AddChild( new Button( "New Project", "add", "primarybutton", ShowCreator ) );

		var body = content.AddChild<Panel>();
		body.AddClass( "body" );

		var projectColumn = body.AddChild<Panel>();
		projectColumn.AddClass( "project-column" );

		var projectLabel = projectColumn.AddChild<Panel>();
		projectLabel.AddClass( "sectionlabel" );
		projectLabel.Add.Label( page == Page.Samples ? "SAMPLES" : "LOCAL PROJECTS", "text" );
		projectLabel.AddChild<Panel>().AddClass( "rule" );

		projectsPanel = projectColumn.AddChild<Panel>();
		projectsPanel.AddClass( "projects" );

		_ = FillNewsAsync( body );

		RefreshProjects();
	}

	/// <summary>
	/// Reserve the news rail immediately, then replace its placeholders once the backend
	/// is ready so the project list doesn't shift when news arrives.
	/// </summary>
	async Task FillNewsAsync( Panel body )
	{
		var rail = body.AddChild<Panel>();
		rail.AddClass( "rail" );

		var label = rail.AddChild<Panel>();
		label.AddClass( "sectionlabel" );
		label.Add.Label( "LATEST NEWS", "text" );
		label.AddChild<Panel>().AddClass( "rule" );

		var newsList = rail.AddChild<Panel>();
		newsList.AddClass( "news-list" );

		const int newsCount = 4;
		for ( int i = 0; i < newsCount; i++ )
		{
			var card = newsList.Add.Panel( "newscard placeholder" );
			card.Add.Panel( "image" );
			var text = card.Add.Panel( "text" );
			text.Add.Panel( "title-stub" );
			text.Add.Panel( "date-stub" );
		}

		if ( newsCache is null )
		{
			try
			{
				await LauncherCatalog.Ready;
				newsCache = await LauncherCatalog.Client.GetNewsAsync( newsCount, 0 );
			}
			catch ( Exception )
			{
				if ( !newsList.IsValid() ) return;
				newsList.DeleteChildren( true );
				newsList.Add.Label( "News is currently unavailable.", "news-status" );
				return;
			}
		}

		if ( !newsList.IsValid() ) return;
		newsList.DeleteChildren( true );

		var posts = newsCache;
		if ( posts is null || posts.Length == 0 )
		{
			newsList.Add.Label( "No news yet.", "news-status" );
			return;
		}

		// The freshest artwork becomes the room's lighting
		var media = posts.FirstOrDefault( x => !string.IsNullOrEmpty( x.Media ) )?.Media;

		if ( media is not null && backdrop.IsValid() )
		{
			backdrop.Style.Set( "background-image", $"url( {media} )" );
			backdrop.AddClass( "visible" );
		}

		foreach ( var post in posts )
		{
			var url = post.Url;
			if ( url is not null && !url.StartsWith( "http" ) ) url = $"{PublicCatalogClient.WebsiteUrl}{url}";
			if ( url is not null ) url += url.Contains( '?' ) ? "&utm_source=launcher" : "?utm_source=launcher";

			var card = newsList.Add.Panel( "newscard" );
			card.AddEventListener( "onclick", () => LauncherCatalog.Open( url ) );

			var thumbnail = !string.IsNullOrWhiteSpace( post.ImageThumb ) ? post.ImageThumb
				: !string.IsNullOrWhiteSpace( post.Image ) ? post.Image : post.Media;

			if ( !string.IsNullOrWhiteSpace( thumbnail ) )
			{
				var image = card.AddChild<Panel>();
				image.AddClass( "image" );
				image.Style.Set( "background-image", $"url( {thumbnail} )" );
			}

			var text = card.AddChild<Panel>();
			text.AddClass( "text" );
			text.Add.Label( post.Title, "title" );
			text.Add.Label( RelativeTime( post.Created.LocalDateTime ), "date" );
		}
	}

	static PublicNewsSummary[] newsCache;

	string SortIcon() => sort switch
	{
		SortMethod.Name => "sort_by_alpha",
		SortMethod.Org => "groups",
		_ => "calendar_month",
	};

	void OpenSortMenu()
	{
		PopupMenu.Open( Window, new PopupMenu.Item[]
		{
			new( "Most Recent", () => SetSort( SortMethod.Date ), "calendar_month" ),
			new( "Name", () => SetSort( SortMethod.Name ), "sort_by_alpha" ),
			new( "Organization", () => SetSort( SortMethod.Org ), "groups" ),
		}, sortButton );
	}

	void SetSort( SortMethod method )
	{
		sort = method;
		sortButton.Icon = SortIcon();
		RefreshProjects();
	}

	/// <summary>
	/// Rebuild the list for the current page - projects shows pinned then local, samples shows
	/// the sample projects that ship with the engine.
	/// </summary>
	void RefreshProjects()
	{
		if ( !projectsPanel.IsValid() ) return;

		projectsPanel.DeleteChildren( true );
		rowProjects.Clear();
		animIndex = 0;

		var projects = ProjectList.GetAll().Where( x => !x.IsBuiltIn ).ToList();

		var samples = page == Page.Samples ? this.samples ??= FindSamples() : [];

		projects = sort switch
		{
			SortMethod.Name => projects.OrderBy( x => x.Config.Title ).ToList(),
			SortMethod.Org => projects.OrderBy( OrganizationTitle ).ToList(),
			_ => projects.OrderByDescending( x => x.LastOpened ).ToList(),
		};

		if ( filter.Length > 0 )
		{
			bool Matches( Project x ) =>
				(x.Config.Title?.Contains( filter, StringComparison.OrdinalIgnoreCase ) ?? false) ||
				(OrganizationTitle( x )?.Contains( filter, StringComparison.OrdinalIgnoreCase ) ?? false);

			projects = projects.Where( Matches ).ToList();
			samples = samples.Where( Matches ).ToList();
		}

		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		var local = projects.Where( x => !x.ConfigFilePath.StartsWith( samplesPath, comparison ) ).ToList();

		if ( page == Page.Samples )
		{
			countLabel.Text = samples.Count.ToString();
			topHit = samples.FirstOrDefault();

			AddGroup( null, samples );
		}
		else
		{
			countLabel.Text = local.Count.ToString();
			topHit = local.OrderByDescending( x => x.Pinned ).FirstOrDefault();

			AddGroup( "Pinned", local.Where( x => x.Pinned ) );
			AddGroup( null, local.Where( x => !x.Pinned ) );
		}

		if ( projectsPanel.ChildrenCount == 0 )
			AddEmptyState();
	}

	/// <summary>
	/// The sample projects that ship beside the engine. They are content rather than part of
	/// the saved list, and the launcher has to come up without them - an install that never
	/// got the content depot has no samples folder at all.
	/// </summary>
	List<Project> FindSamples()
	{
		var samples = new List<Project>();

		try
		{
			foreach ( var dir in System.IO.Directory.EnumerateDirectories( "samples/" ) )
			{
				var file = System.IO.Directory.EnumerateFiles( dir, "*.sbproj" ).FirstOrDefault();
				if ( file is null ) continue;

				var sample = ProjectList.TryAddFromFile( file );
				if ( sample is not null ) samples.Add( sample );
			}
		}
		catch ( Exception e )
		{
			Log.Info( $"Couldn't read the samples folder: {e.Message}" );
		}

		return samples;
	}

	void AddGroup( string title, IEnumerable<Project> projects )
	{
		var list = projects.ToList();
		if ( list.Count == 0 ) return;

		if ( title is not null )
		{
			var label = projectsPanel.AddChild<Panel>();
			label.AddClass( "sectionlabel" );
			label.Add.Label( title.ToUpperInvariant(), "text" );
			label.AddChild<Panel>().AddClass( "rule" );
			Stagger( label );
		}

		foreach ( var project in list )
		{
			BuildRow( project );
		}
	}

	void AddEmptyState()
	{
		var empty = projectsPanel.AddChild<Panel>();
		empty.AddClass( "empty" );
		empty.Add.Icon( "rocket_launch", "icon" );

		if ( filter.Length > 0 )
		{
			empty.Add.Label( $"Nothing matches \"{filter}\"", "title" );
			empty.Add.Label( "Try a different search.", "hint" );
		}
		else
		{
			empty.Add.Label( "No projects yet", "title" );
			empty.Add.Label( "Create one to get started.", "hint" );
		}
	}

	void Stagger( Panel panel )
	{
		// Invariant - this is CSS, not something anyone reads. Formatted in a comma-decimal
		// culture the delay would come back out as whole seconds
		panel.Style.Set( "animation-delay", FormattableString.Invariant( $"{animIndex * 0.025f:0.000}s" ) );
		animIndex++;
	}

	void BuildRow( Project project )
	{
		var row = projectsPanel.AddChild<Panel>();
		row.AddClass( "projectrow" );
		Stagger( row );

		// Opening is deliberate: the Open button, a double click, or Enter in search. A stray
		// click on the row does nothing, and right click is the context menu - two of them
		// in a row is two context menus, not a launch
		row.AddEventListener( "ondoubleclick", e =>
		{
			if ( e is MousePanelEvent mouse && mouse.Button != "mouseleft" ) return;
			OpenProject( project );
		} );
		row.AddEventListener( "onrightclick", () => OpenRowMenu( project ) );

		var title = project.Config.Title;

		var thumb = row.AddChild<Panel>();
		thumb.AddClass( "thumb" );
		thumb.Style.Set( "background-image", ChipGradient( project ) );

		var letter = thumb.Add.Label( string.IsNullOrEmpty( title ) ? "?" : title.Substring( 0, 1 ).ToUpperInvariant() );

		var text = row.AddChild<Panel>();
		text.AddClass( "text" );
		text.Add.Label( title, "name" );

		var org = project.Config.Org == "local" ? "Local" : OrganizationTitle( project );
		text.Add.Label( $"{org} · {RelativeTime( project.LastOpened.LocalDateTime )}", "sub" );

		// Lit while an editor is open on this project - see WatchRunningEditorsAsync
		var runningTag = row.AddChild<Panel>();
		runningTag.AddClass( "runningtag" );
		runningTag.Add.Icon( "circle", "icon" );
		runningTag.Add.Label( "Running", "running-label" );

		var launchingTag = row.AddChild<Panel>();
		launchingTag.AddClass( "launchingtag" );
		launchingTag.Add.Icon( "hourglass_top", "icon" );
		launchingTag.Add.Label( "Launching", "launching-label" );

		var path = ProjectPath( project );
		rowProjects[row] = path;
		row.SetClass( "running", runningProjects.Contains( path ) );
		row.SetClass( "launching", launchingProjects.ContainsKey( path ) );

		var stats = row.AddChild<Panel>();
		stats.AddClass( "statswrap" );

		_ = LoadPackageAsync( thumb, letter, stats, project );

		if ( project.Config.TryGetMeta( "ControlModes", out JsonElement modes ) && modes.TryGetProperty( "VR", out var vr ) && vr.ValueKind == JsonValueKind.True )
			row.Add.Panel( "badge" ).Add.Icon( "panorama_photosphere", "icon" );

		if ( project.Pinned )
			row.Add.Panel( "badge pin" ).Add.Icon( "push_pin", "icon" );

		row.AddChild( new Button( "Open", "play_arrow", "open", () => OpenProject( project ) ) );
	}

	// What the backend told us about each published project, for stats and the context menu
	readonly Dictionary<string, PublicPackageSummary> packages = new();

	string OrganizationTitle( Project project ) => packages.TryGetValue( project.Config.FullIdent, out var package ) ? package.Org.Title ?? project.Config.Org : project.Config.Org;

	/// <summary>
	/// A published project has a life on the backend - a real thumbnail, ratings, players.
	/// Fill them into the row when they arrive.
	/// </summary>
	async Task LoadPackageAsync( Panel thumb, Panel letter, Panel stats, Project project )
	{
		if ( project.Config.Org is null or "local" ) return;

		var ident = $"{project.Config.Org}.{project.Config.Ident}";

		PublicPackageSummary package;

		try
		{
			await LauncherCatalog.Ready;
			package = await LauncherCatalog.GetPackageAsync( ident );
		}
		catch ( Exception )
		{
			return;
		}

		if ( package is null ) return;

		packages[ident] = package;

		if ( !string.IsNullOrEmpty( package.Thumb ) && thumb.IsValid() )
		{
			thumb.Style.Set( "background-image", $"url( {package.Thumb} )" );
			letter.Delete();
		}

		if ( !stats.IsValid() ) return;

		var votes = package.VotesUp + package.VotesDown;
		if ( votes > 0 )
			Stat( stats, "thumb_up", $"{package.VotesUp * 100 / votes}%", "rating" );

		if ( package.UsersNow > 0 )
			Stat( stats, "person", $"{Compact( package.UsersNow )} playing", "playing" );
		else if ( (package.UsageStats?.Total.Users ?? 0) > 0 )
			Stat( stats, "group", $"{Compact( (package.UsageStats?.Total.Users ?? 0) )} players", "players" );
	}

	static void Stat( Panel stats, string icon, string text, string className )
	{
		var stat = stats.AddChild<Panel>();
		stat.AddClass( $"stat {className}" );
		stat.Add.Icon( icon, "icon" );
		stat.Add.Label( text );
	}

	static string Compact( long value ) => value switch
	{
		>= 1_000_000 => $"{value / 1_000_000.0:0.#}m",
		>= 10_000 => $"{value / 1_000}k",
		>= 1_000 => $"{value / 1_000.0:0.#}k",
		_ => value.ToString(),
	};

	/// <summary>
	/// Every project gets a chip of its own - a gradient keyed off its identity, so the same
	/// project always wears the same colors.
	/// </summary>
	static string ChipGradient( Project project )
	{
		var hash = StableHash( project.Config.Ident ?? project.Config.Title ?? "?" );

		// Knuth spread - neighbouring hashes land far apart on the wheel
		var hue = (hash * 2654435761u) % 360;
		Color from = new ColorHsv( hue, 0.50f, 0.48f );
		Color to = new ColorHsv( (hue + 45) % 360, 0.60f, 0.28f );

		return $"linear-gradient( 45deg, {to.Hex} 0%, {from.Hex} 100% )";
	}

	/// <summary>
	/// FNV-1a. string.GetHashCode is randomized per run, and the chips shouldn't reshuffle
	/// every launch.
	/// </summary>
	static uint StableHash( string text )
	{
		var hash = 2166136261u;

		foreach ( var c in text )
		{
			hash ^= c;
			hash *= 16777619u;
		}

		return hash;
	}

	static string RelativeTime( DateTime time )
	{
		if ( time.Year <= 2000 ) return "never opened";

		var span = DateTime.Now - time;

		if ( span.TotalDays < 1 ) return "today";
		if ( span.TotalDays < 2 ) return "yesterday";
		if ( span.TotalDays < 31 ) return $"{(int)span.TotalDays} days ago";
		if ( span.TotalDays < 62 ) return "last month";
		if ( time.Year == DateTime.Now.Year ) return "this year";

		return time.Year.ToString();
	}

	void OpenRowMenu( Project project )
	{
		var items = new List<PopupMenu.Item>();

		// The row's normal opening is blocked while an editor is on the project - this is the
		// deliberate way to get a second instance
		if ( runningProjects.Contains( ProjectPath( project ) ) )
			items.Add( new( "Launch Another Instance", () => LaunchProject( project ), "rocket_launch" ) );

		items.Add( new( project.Pinned ? "Unpin" : "Pin", () =>
		{
			project.Pinned = !project.Pinned;
			ProjectList.SaveList();
			RefreshProjects();
		}, "push_pin" ) );

		items.Add( new( "Open Folder", () => LauncherCatalog.Open( System.IO.Path.GetDirectoryName( project.ConfigFilePath ) ), "folder" ) );

		// Published projects have a page on the backend
		if ( packages.TryGetValue( $"{project.Config.Org}.{project.Config.Ident}", out var package ) && package.Url is not null )
		{
			items.Add( new( $"View on {PublicCatalogClient.WebsiteTitle}", () => LauncherCatalog.Open( package.Url ), "open_in_new" ) );
		}

		items.Add( null );
		items.Add( new( "Remove From List", () =>
		{
			ProjectList.Remove( project );
			samples = null;
			ProjectList.SaveList();
			RefreshProjects();
		}, "delete" ) );

		PopupMenu.Open( Window, items );
	}

	/// <summary>
	/// Add a project that already exists on disk - pick its .sbproj and it joins the list.
	/// </summary>
	async Task AddExistingProjectAsync()
	{
		var path = await Window.PickOpenFile( null, "Project files|sbproj" );
		if ( string.IsNullOrEmpty( path ) ) return;

		AddProjectFromPath( path );
	}

	/// <summary>
	/// Whether this path could join the list - a .sbproj, or a folder that might hold one.
	/// </summary>
	static bool CouldBeProject( string path )
		=> path.EndsWith( ".sbproj", StringComparison.OrdinalIgnoreCase ) || System.IO.Directory.Exists( path );

	/// <summary>
	/// Add the project at this path to the list. A folder counts when there's a .sbproj inside.
	/// </summary>
	void AddProjectFromPath( string path )
	{
		if ( System.IO.Directory.Exists( path ) )
			path = System.IO.Directory.EnumerateFiles( path, "*.sbproj" ).FirstOrDefault();

		if ( path is null || !path.EndsWith( ".sbproj", StringComparison.OrdinalIgnoreCase ) ) return;

		var project = ProjectList.TryAddFromFile( path );
		if ( project is null ) return;

		ProjectList.SaveList();

		// Land where the new row is
		SetPage( Page.Projects );
		RefreshProjects();
	}

	static string ProjectPath( Project project ) => System.IO.Path.GetFullPath( project.ConfigFilePath );

	/// <summary>
	/// Open a project - unless an editor is already on the project or it is still starting.
	/// </summary>
	void OpenProject( Project project )
	{
		var path = ProjectPath( project );
		if ( runningProjects.Contains( path ) || launchingProjects.ContainsKey( path ) )
			return;

		LaunchProject( project );
	}

	/// <summary>
	/// Open the standalone panel controls and layout gallery.
	/// </summary>
	void LaunchPanelGallery()
	{
		Process.Start( new ProcessStartInfo( NativeLibraryPaths.GetExecutablePath( "bin/managed/panelgallery" ) )
		{
			UseShellExecute = OperatingSystem.IsWindows(),
			CreateNoWindow = true,
			WorkingDirectory = Environment.CurrentDirectory
		} );

		if ( LauncherPreferences.CloseOnLaunch ) Window.Dispose();
	}

	/// <summary>
	/// Launch the editor on a project - hand off directly to sbox-dev.
	/// </summary>
	void LaunchProject( Project project )
	{
		var path = ProjectPath( project );
		var info = new ProcessStartInfo
		{
			FileName = NativeLibraryPaths.GetExecutablePath( "sbox-dev" ),
			UseShellExecute = false,
			CreateNoWindow = true,
			WorkingDirectory = Environment.CurrentDirectory
		};

		foreach ( var argument in Environment.GetCommandLineArgs().Skip( 1 ) )
			info.ArgumentList.Add( argument );

		info.ArgumentList.Add( "-project" );
		info.ArgumentList.Add( project.ConfigFilePath );

		Process process;
		try
		{
			process = Process.Start( info );
			if ( process is null ) throw new InvalidOperationException( "The editor process was not created." );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't launch editor for {project.ConfigFilePath}" );
			return;
		}

		launchingProjects[path] = process;
		project.LastOpened = DateTimeOffset.Now;
		ProjectList.SaveList();
		UpdateProjectRows();

		if ( LauncherPreferences.CloseOnLaunch )
		{
			Window.Dispose();
			return;
		}

		RefreshProjects();
	}

	//
	// New project
	//

	void ShowCreator()
	{
		content.DeleteChildren( true );

		var creator = content.AddChild( new ProjectCreatorPanel() );

		creator.OnDone = configPath =>
		{
			if ( configPath is not null )
			{
				var project = ProjectList.TryAddFromFile( configPath );
				ProjectList.SaveList();

				if ( project is not null )
				{
					// So the new project isn't hidden by the search
					filter = "";
					ShowHome();
					OpenProject( project );
					return;
				}
			}

			ShowHome();
		};
	}

	/// <summary>Exercise launcher screens and persisted data in the published executable, including NativeAOT.</summary>
	internal async Task SmokeTest()
	{
		try
		{
			CompiledUiSmoke.Check();
			await LauncherCatalog.Ready.WaitAsync( TimeSpan.FromSeconds( 20 ) );
			await Task.Delay( 500 );
			await CheckRenderedText();
			await CheckThumbnailImages();
			if ( PanelHost.SceneServices is not null ) throw new Exception( "A window-only launcher installed scene services." );
			PlaySound( "ui.navigate.forward" );
			// An unsupported JSON contract mustn't silently turn the user's project list into an empty one.
			if ( DesktopApplication.Current.Config.FileExists( "/addons.json" ) )
			{
				using var json = System.Text.Json.JsonDocument.Parse( DesktopApplication.Current.Config.ReadAllText( "/addons.json" ) );
				foreach ( var entry in json.RootElement.EnumerateArray() )
				{
					var path = entry.GetProperty( "Path" ).GetString();
					if ( !System.IO.File.Exists( path ) ) continue;
					if ( !ProjectList.GetAll().Any( p => string.Equals( p.ConfigFilePath, Project.NormalizeConfigFilePath( path ), StringComparison.OrdinalIgnoreCase ) ) )
						throw new Exception( $"Project wasn't loaded: {path}" );
				}
			}

			var files = new MemoryFileSystem();
			try
			{
				var cookie = new CookieContainer( "smoke", noexpire: true, fileSystem: files );
				cookie.Set( "enabled", true );
				cookie.SetString( "folder", "test folder" );
				cookie.Dispose();
				cookie = new CookieContainer( "smoke", noexpire: true, fileSystem: files );
				try
				{
					if ( !cookie.Get( "enabled", false ) || cookie.GetString( "folder" ) != "test folder" )
						throw new Exception( "Preferences didn't round-trip." );
				}
				finally { cookie.Dispose(); }
			}
			finally { files.Dispose(); }

			SetPage( Page.Samples );
			await Task.Delay( 500 );
			if ( samples is not { Count: > 0 } ) throw new Exception( "No sample projects loaded." );
			ShowCreator();
			await Task.Delay( 500 );
			content.Descendants.OfType<ProjectCreatorPanel>().Single().CheckSmokeTest();
			SetPage( Page.Projects );
			await LauncherCatalog.Ready.WaitAsync( TimeSpan.FromSeconds( 20 ) );
			var posts = await LauncherCatalog.Client.GetNewsAsync( 1, 0 ).WaitAsync( TimeSpan.FromSeconds( 20 ) );
			if ( posts is not { Length: > 0 } || string.IsNullOrEmpty( posts[0].Title ) ) throw new Exception( "News response was empty." );
			await Task.Delay( 500 );
			var unexpectedAssemblies = AppDomain.CurrentDomain.GetAssemblies()
				.Select( assembly => assembly.GetName().Name )
				.Where( name => Sandbox.Diagnostics.Logging.UseSimpleSink && name == "NLog" || name is "Sandbox.Engine" or "Sandbox.AppSystem" or "Sandbox.Tools" or "Sandbox.Services" or "Refit" or "protobuf-net" or "protobuf-net.Core" or "Sandbox.Compiling" or "Sandbox.Hotload" or "Borealis" or "Borealis.Backend" or "Borealis.Source2" or "Borealis.Slang" || name.StartsWith( "Microsoft.CodeAnalysis", StringComparison.Ordinal ) )
				.ToArray();
			if ( unexpectedAssemblies.Length > 0 ) throw new Exception( $"Launcher loaded higher-tier assemblies: {string.Join( ", ", unexpectedAssemblies )}." );
			using ( var process = System.Diagnostics.Process.GetCurrentProcess() )
				foreach ( System.Diagnostics.ProcessModule module in process.Modules )
					if ( module.ModuleName.Contains( "slang-compiler", StringComparison.OrdinalIgnoreCase ) || module.ModuleName.Contains( "spirv_optimizer", StringComparison.OrdinalIgnoreCase ) )
						throw new Exception( $"Launcher loaded the native shader compiler: {module.ModuleName}." );
			Log.Info( $"Launcher smoke test passed: {ProjectList.GetAll().Count()} projects, samples, templates, preferences and news." );
		}
		catch ( Exception e )
		{
			Launcher.SmokeTestFailed = true;
			Log.Error( e, "Launcher smoke test failed" );
		}
		finally { Window.RequestClose(); }
	}

	async Task CheckThumbnailImages()
	{
		var files = new MemoryFileSystem();
		var mounted = DesktopApplication.Current.FileMount;
		var path = $"models/launcher-smoke-{Guid.NewGuid():N}.vmdl";
		try
		{
			using var bitmap = new Bitmap( 2, 2 );
			bitmap.SetPixels( new[] { Color.Red, Color.Red, Color.Red, Color.Red } );
			files.WriteAllBytes( path + "_c.t.png", bitmap.ToPng() );
			mounted.Mount( files );
			using var thumbnail = await Texture.LoadAsync( "thumb:" + path ).WaitAsync( TimeSpan.FromSeconds( 5 ) );
			if ( thumbnail is null || thumbnail.Width != 2 || thumbnail.Height != 2 )
				throw new Exception( "Baked thumbnail did not load." );
			if ( thumbnail.GetPixels().Any( p => p.r < 250 || p.g > 5 || p.b > 5 || p.a < 250 ) )
				throw new Exception( "Baked thumbnail pixels did not survive upload." );

			using var missing = await Texture.LoadAsync( "thumb:" + path + ".missing" ).WaitAsync( TimeSpan.FromSeconds( 5 ) );
			if ( missing is null || !missing.IsLoaded || missing.Width != 1 || missing.GetPixels().Any( p => p.a != 0 ) )
				throw new Exception( "Unavailable scene thumbnail did not finish as a transparent placeholder." );
			Log.Info( "Thumbnail image check passed." );
		}
		finally
		{
			mounted.UnMount( files );
			files.Dispose();
		}
	}

	async Task CheckRenderedText()
	{
		static void Capture( Editor.PanelWindow window, Color32[] pixels, string name )
		{
			var folder = Environment.GetEnvironmentVariable( "SBOX_LAUNCHER_CAPTURE" );
			if ( string.IsNullOrWhiteSpace( folder ) ) return;
			Directory.CreateDirectory( folder );
			var size = window.Core.Surface.Size;
			using var bitmap = new Bitmap( (int)size.x, (int)size.y );
			bitmap.SetPixels( pixels.Select( p => (Color)p ).ToArray() );
			File.WriteAllBytes( Path.Combine( folder, name + ".png" ), bitmap.ToPng() );
		}

		Capture( Window, Window.Core.RenderToPixels(), "launcher" );
		using var probe = new Editor.PanelWindow( "Text rendering check", new Vector2( 320, 96 ), null, borderless: true );
		probe.Root.Style.BackgroundColor = Color.Black;
		var label = probe.Root.AddChild<Label>();
		label.Style.Position = PositionMode.Absolute;
		label.Style.Left = 16;
		label.Style.Top = 16;
		label.Style.FontFamily = "Roboto";
		label.Style.FontSize = 32;
		label.Style.FontColor = Color.White;
		label.Text = "AaBb 0123";
		await Task.Delay( 250 );
		var withText = probe.Core.RenderToPixels();
		Capture( probe, withText, "text" );
		Log.Info( $"Text check: fonts={FontManager.Instance.FontFamilies.Count()}, measured={label._textBlock?.MeasuredSize}, render={Sandbox.UI.TextBlock.ui_rendertext}" );
		label.Text = "";
		await Task.Delay( 250 );
		var withoutText = probe.Core.RenderToPixels();
		var ink = 0;
		for ( int i = 0; i < withText.Length; i++ )
		{
			if ( withText[i].r > withoutText[i].r + 32 && withText[i].g > withoutText[i].g + 32 && withText[i].b > withoutText[i].b + 32 ) ink++;
		}
		if ( ink < 100 ) throw new Exception( $"Text did not reach the rendered image ({ink} ink pixels)." );
		Log.Info( $"Text rendering check passed: {ink} ink pixels." );

		var entry = probe.Root.AddChild<TextEntry>();
		entry.Text = "abc";
		entry.CaretPosition = 3;
		var input = new InputEventQueue();
		input.AddButtonTyped( "backspace", 0, default );
		input.TickFocused( entry );
		if ( entry.Text != "ab" ) throw new Exception( "Text entry did not handle queued Backspace." );
		input.AddKeyTyped( 'Z' );
		input.TickFocused( entry );
		if ( entry.Text != "abZ" ) throw new Exception( "Text entry did not handle queued typing." );
		Log.Info( "Text input check passed." );
	}
}
