using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Text.RegularExpressions;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;

namespace Editor;

/// <summary>
/// What the editor has been compiling: assets and shaders compiling now, those that failed and why, and the last ones that
/// compiled. Selecting one shows how it went; double-clicking opens it.
/// </summary>
[StyleSheet.Inline( "asset-compiles", Styles )]
internal sealed partial class AssetCompilesWindow : Panel
{
	public const string Title = "Asset Compiles";

	readonly PanelWindow window;
	readonly Panel list;
	readonly Panel details;
	readonly Panel progress;
	readonly Panel progressFill;
	readonly Sandbox.UI.StatusBar footer;
	readonly PanelButton clear;
	readonly Dictionary<string, Panel> rows = new( StringComparer.OrdinalIgnoreCase );
	readonly List<(PanelLabel Label, DateTime Since)> elapsed = [];
	List<AssetCompiles.Entry> entries = [];
	int version = -1;
	string selected;
	string message;

	/// <summary>
	/// The entry the details show. Entries are replaced when they change, so while it's the same one they stay as they are.
	/// </summary>
	AssetCompiles.Entry detailed;

	/// <summary>
	/// Opens it, or brings it to the front if it's open.
	/// </summary>
	[Menu( "Editor", "Debug/Asset Compiles", "category" )]
	public static void Open()
	{
		var existing = PanelWindow.All.SelectMany( x => x.Root.Children ).OfType<AssetCompilesWindow>().FirstOrDefault();
		if ( existing is not null )
		{
			existing.window.Focus();
			return;
		}

		var window = new PanelWindow( Title, new Vector2( 820, 500 ) ) { MinSize = new Vector2( 600, 340 ) };
		_ = new AssetCompilesWindow( window ) { Parent = window.Root };
		window.MoveToCenter();
		window.Focus();
	}

	AssetCompilesWindow( PanelWindow window )
	{
		this.window = window;
		AddClass( "asset-compiles" );

		var body = Add.Panel( "body" );
		list = body.Add.Panel( "list" );
		details = body.Add.Panel( "details" );

		progress = Add.Panel( "progress" );
		progressFill = progress.Add.Panel( "progress-fill" );

		footer = AddChild<Sandbox.UI.StatusBar>();
		footer.AddClass( "footer" );
		clear = footer.AddRight( new PanelButton( "Clear Compiled", "clear_all", AssetCompiles.ClearCompiled ) );
	}

	public override void Tick()
	{
		base.Tick();

		var running = AssetCompiles.Progress;
		progress.SetClass( "running", running is not null );
		if ( running is { } p ) progressFill.Style.Width = Length.Percent( 100f * p.Finished / Math.Max( p.Total, 1 ) );

		var failed = AssetCompiles.Failed;
		var text = running is { } r ? $"Compiling {r.Finished} of {r.Total}"
			: failed > 0 ? (failed == 1 ? "1 asset failed" : $"{failed} assets failed")
			: "All assets compiled";

		if ( text != message ) footer.ShowMessage( message = text, seconds: 0 );

		foreach ( var (label, since) in elapsed )
		{
			var seconds = $"{(int)(DateTime.Now - since).TotalSeconds} s";
			if ( label.Text != seconds ) label.Text = seconds;
		}

		if ( version == AssetCompiles.Version ) return;
		version = AssetCompiles.Version;
		Rebuild();
	}

	/// <summary>
	/// Compiling first, then what failed, then what compiled; the latest first in each.
	/// </summary>
	void Rebuild()
	{
		entries = [.. AssetCompiles.All.OrderBy( x => x.Status ).ThenByDescending( x => x.Time )];
		clear.Disabled = !entries.Any( x => x.Status == AssetCompiles.Status.Compiled );

		// A failure is what to look at first
		if ( !entries.Any( x => Same( x.Path, selected ) ) )
			selected = entries.FirstOrDefault( x => x.Status is AssetCompiles.Status.Failed or AssetCompiles.Status.Blocked )?.Path;

		list.DeleteChildren( true );
		rows.Clear();
		elapsed.Clear();

		string heading = null;
		foreach ( var entry in entries )
		{
			var group = entry.Status switch
			{
				AssetCompiles.Status.Compiling => "Compiling",
				AssetCompiles.Status.Compiled => "Compiled",
				_ => "Failed",
			};

			if ( group != heading ) AddText( list, heading = group, "heading" );
			rows[entry.Path] = Row( entry );
		}

		if ( entries.Count == 0 ) AddText( list, "Nothing has compiled since the editor opened.", "empty" );

		ShowDetails();
	}

	Panel Row( AssetCompiles.Entry entry )
	{
		var row = list.Add.Panel( $"entry {StatusClass( entry.Status )}" );
		row.SetClass( "selected", Same( entry.Path, selected ) );

		if ( entry.Status == AssetCompiles.Status.Compiling ) row.Add.Panel( "spinner" );
		else row.Add.Icon( StatusIcon( entry.Status ), "status-icon" );

		var text = row.Add.Panel( "text" );
		AddText( text, System.IO.Path.GetFileName( entry.Path ), "name" );
		AddText( text, entry.Status is AssetCompiles.Status.Failed or AssetCompiles.Status.Blocked ? Headline( entry ) : Folder( entry.Path ), "detail" );

		var meta = AddText( row, entry.Time.ToString( "T" ), "meta" );
		if ( entry.Status == AssetCompiles.Status.Compiling ) elapsed.Add( (meta, entry.Time) );

		row.AddEventListener( "onclick", () => SelectEntry( entry.Path ) );
		row.AddEventListener( "ondoubleclick", () => OpenAsset( entry.Path ) );
		return row;
	}

	void SelectEntry( string path )
	{
		selected = path;
		foreach ( var (rowPath, row) in rows ) row.SetClass( "selected", Same( rowPath, path ) );
		ShowDetails();
	}

	/// <summary>
	/// The selected asset: where it is, how its compile went, and what its compiler said.
	/// </summary>
	void ShowDetails()
	{
		var entry = entries.FirstOrDefault( x => Same( x.Path, selected ) );

		// Unchanged, so its log keeps its place while others compile
		if ( entry is not null && ReferenceEquals( entry, detailed ) ) return;

		detailed = entry;
		details.DeleteChildren( true );

		if ( entry is null )
		{
			if ( entries.Count > 0 ) AddText( details, "Select an asset to see how it compiled.", "empty" );
			return;
		}

		var header = details.Add.Panel( "header" );
		var titles = header.Add.Panel( "titles" );
		AddText( titles, System.IO.Path.GetFileName( entry.Path ), "title" );
		AddText( titles, DisplayPath( entry.Path ), "path" );
		header.AddChild( new PanelButton( "Open", "open_in_new", () => OpenAsset( entry.Path ) ) );
		header.AddChild( new PanelButton( null, "folder_open", () => EditorUtility.OpenFolder( entry.Path ) ) { Tooltip = "Show in Explorer" } );

		AddText( details, Summary( entry ), $"summary {StatusClass( entry.Status )}" );

		if ( entry.Status is AssetCompiles.Status.Failed or AssetCompiles.Status.Blocked && entry.Problems is not { Count: > 0 } )
			AddText( details, Headline( entry ), "headline" );

		if ( entry.Problems is { Count: > 0 } problems )
		{
			var problemList = details.Add.Panel( "problems" );
			var editor = ShaderEditor();
			foreach ( var problem in problems )
			{
				var row = problemList.Add.Panel( "problem" );
				AddText( row, problem.Line > 0 ? $"{System.IO.Path.GetFileName( problem.File )}:{problem.Line}" : System.IO.Path.GetFileName( problem.File ), "location" );
				AddText( row, Sentence( problem.Message ), "message" );

				if ( editor is null || ProblemFile( entry, problem ) is not { } file ) continue;

				row.AddClass( "link" );
				row.Tooltip = problem.Line > 0 ? $"Open in {editor.Title} at line {problem.Line}" : $"Open in {editor.Title}";
				row.AddEventListener( "onclick", () => editor.OpenFile( file, problem.Line > 0 ? problem.Line : null ) );
			}
		}

		if ( entry.Error is { Length: > 0 } error )
		{
			var log = details.Add.Panel( "log" );
			foreach ( var line in error.ReplaceLineEndings( "\n" ).Split( '\n' ) )
				log.Add.Label( line, "line" );
		}
	}

	static string Summary( AssetCompiles.Entry entry )
	{
		var time = entry.Time.ToString( "T" );
		var took = entry.Duration is { } duration ? $" in {FormatDuration( duration )}" : "";

		return entry.Status switch
		{
			AssetCompiles.Status.Compiling => $"Compiling since {time}",
			AssetCompiles.Status.Compiled => $"Compiled{took} at {time}",
			AssetCompiles.Status.Blocked => $"Couldn't compile at {time}",
			_ => $"Failed{took} at {time}",
		};
	}

	static string FormatDuration( TimeSpan duration ) => duration.TotalSeconds < 1 ? $"{duration.TotalMilliseconds:0} ms" : $"{duration.TotalSeconds:0.0} s";

	static string StatusClass( AssetCompiles.Status status ) => status.ToString().ToLowerInvariant();

	static string StatusIcon( AssetCompiles.Status status ) => status switch
	{
		AssetCompiles.Status.Compiled => "check_circle",
		AssetCompiles.Status.Blocked => "block",
		_ => "error",
	};

	/// <summary>
	/// Where an asset is, as the asset browser shows it.
	/// </summary>
	static string DisplayPath( string path ) => AssetSystem.FindByPath( path )?.RelativePath ?? path;

	static string Folder( string path ) => System.IO.Path.GetDirectoryName( DisplayPath( path ) )?.Replace( '\\', '/' ) is { Length: > 0 } folder ? folder : "/";

	/// <summary>
	/// What went wrong, in a line: the first error its compiler located, else the first it logged, else why the build
	/// couldn't build it.
	/// </summary>
	static string Headline( AssetCompiles.Entry entry )
	{
		if ( entry.Problems is { Count: > 0 } problems ) return Sentence( problems[0].Message );

		// A content build's error starts with its own reason, then what the compiler logged
		var lines = (entry.Error ?? "").ReplaceLineEndings( "\n" ).Split( '\n' ).Select( x => x.Trim() ).Where( x => x.Length > 0 ).ToList();
		var logged = lines.Skip( entry.Shader ? 0 : 1 ).FirstOrDefault( x => x.Contains( "error", StringComparison.OrdinalIgnoreCase ) );
		if ( logged is not null ) return Sentence( NativePrefix.Replace( logged, "" ) );

		var reason = lines.FirstOrDefault() ?? "";
		return Sentence( reason switch
		{
			"compile failed" or "describe failed" => "failed to compile",
			_ when ReadFailed.Match( reason ) is { Success: true } read => $"blocked by {read.Groups["name"].Value}",
			_ => reason,
		} );
	}

	static string Sentence( string text ) => text.Length > 0 ? char.ToUpperInvariant( text[0] ) + text[1..] : text;

	/// <summary>
	/// The function and line a native compiler starts a message with: "LoadVfxAndFeatureCombo(1278): "
	/// </summary>
	static readonly Regex NativePrefix = new( @"^[\w:~<>]+\(\d+\):\s*" );

	/// <summary>
	/// A compile that ran, but read an asset that failed: "read mod:x.vtex, which failed"
	/// </summary>
	static readonly Regex ReadFailed = new( @"^read (?<name>.+), which failed$" );

	static bool Same( string a, string b ) => string.Equals( a, b, StringComparison.OrdinalIgnoreCase );

	static PanelLabel AddText( Panel parent, string text, string classes )
	{
		var label = parent.Add.Label( text, classes );
		label.Selectable = false;
		return label;
	}

	static void OpenAsset( string path )
	{
		if ( AssetSystem.FindByPath( path ) is { } asset ) asset.OpenInEditor();
		else EditorUtility.OpenFile( path );
	}

	/// <summary>
	/// VS Code, which shaders open in from the asset browser too; null if it isn't installed.
	/// </summary>
	static ICodeEditor ShaderEditor()
	{
		var editor = EditorTypeLibrary.GetTypes<ICodeEditor>().FirstOrDefault( x => x.Name == "VisualStudioCode" )?.Create<ICodeEditor>();
		return editor?.IsInstalled() == true ? editor : null;
	}

	/// <summary>
	/// The file an error is in on disk, or null if it can't be found. Errors in the shader itself always find it.
	/// </summary>
	static string ProblemFile( AssetCompiles.Entry entry, AssetCompiles.Problem problem )
	{
		if ( FileSystem.Mounted.GetFullPath( problem.File ) is { } file && System.IO.File.Exists( file ) ) return file;
		return Same( System.IO.Path.GetFileName( problem.File ), System.IO.Path.GetFileName( entry.Path ) ) ? entry.Path : null;
	}
}
