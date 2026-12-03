using System;
using System.IO;

namespace Editor;

/// <summary>
/// The shader upgrade prompt: a project's VFX shaders, one row each with its own Upgrade button, Upgrade all, and (when
/// the editor asks on opening a project) "Don't ask again for this project". Each row shows what its upgrade did
/// (<see cref="ShaderUpgrade.UpgradeAsync"/>): upgraded and compiles, upgraded with notes, or failed and why. The asset
/// browser's "Upgrade to Slang" opens it for one shader and starts that upgrade at once.
/// </summary>
public sealed class ShaderUpgradeWindow : Dialog
{
	readonly string root;
	readonly List<Row> rows = new();
	readonly Label summary;
	readonly Button upgradeAll;
	bool busy;

	/// <summary>Open the window for <paramref name="shaders"/> (absolute paths), named relative to <paramref name="root"/>.</summary>
	public static ShaderUpgradeWindow Open( IReadOnlyList<string> shaders, string root, bool prompt = false, bool upgradeNow = false, bool overwrite = false )
	{
		var window = new ShaderUpgradeWindow( shaders, root, prompt );
		window.Show();
		if ( upgradeNow ) _ = window.UpgradeAll( overwrite );
		return window;
	}

	ShaderUpgradeWindow( IReadOnlyList<string> shaders, string root, bool prompt ) : base( EditorWindow )
	{
		this.root = root;
		Window.Title = "Upgrade shaders to Slang";
		Window.SetWindowIcon( "upgrade" );
		Window.Size = new Vector2( 720, Math.Clamp( 190 + shaders.Count * 30, 260, 640 ) );

		Layout = Layout.Column();
		Layout.Margin = 16;
		Layout.Spacing = 8;

		summary = Layout.Add( new Label( this ) );
		summary.WordWrap = true;

		var about = Layout.Add( new Label( "Upgrading writes each as a Slang .shader in its place, with the same code (a geometry or tessellation stage is dropped, with a note), "
			+ "keeps the original beside it as name.shader.legacy, and compiles it. One that doesn't compile is left as it was. Rename the .legacy back to undo.", this ) );
		about.WordWrap = true;
		about.Color = Theme.TextLight;

		var scroll = Layout.Add( new ScrollArea( this ), 1 );
		scroll.Canvas = new Widget( scroll ) { Layout = Layout.Column() };
		scroll.Canvas.Layout.Spacing = 2;
		foreach ( var shader in shaders )
		{
			var row = new Row( this, shader, Relative( shader ) );
			rows.Add( row );
			scroll.Canvas.Layout.Add( row );
		}

		scroll.Canvas.Layout.AddStretchCell();

		var footer = Layout.AddRow();
		footer.Spacing = 8;
		if ( prompt )
		{
			var dontAsk = footer.Add( new Checkbox( "Don't ask again for this project", this ) );
			dontAsk.Value = ShaderUpgrade.DontAsk;
			dontAsk.StateChanged = _ => ShaderUpgrade.DontAsk = dontAsk.Value;
		}

		footer.AddStretchCell();
		upgradeAll = footer.Add( new Button( "Upgrade all", "upgrade", this ) );
		upgradeAll.Clicked = () => _ = UpgradeAll( false );
		var close = footer.Add( new Button( "Close", this ) );
		close.Clicked = Close;

		Refresh();
	}

	string Relative( string path )
	{
		if ( string.IsNullOrEmpty( root ) ) return Path.GetFileName( path );
		var relative = Path.GetRelativePath( root, path );
		return relative.StartsWith( "..", StringComparison.Ordinal ) ? path : relative.Replace( '\\', '/' );
	}

	/// <summary>The counts line: shaders to go first, then what the upgrades did.</summary>
	void Refresh()
	{
		var left = rows.Count( r => r.Result is null );
		var upgraded = rows.Count( r => r.Result?.Kind == ShaderUpgrade.UpgradeKind.Upgraded );
		var notes = rows.Count( r => r.Result?.Kind == ShaderUpgrade.UpgradeKind.UpgradedWithNotes );
		var failed = rows.Count( r => r.Result?.Kind == ShaderUpgrade.UpgradeKind.Failed );

		var parts = new List<string> { $"{rows.Count} VFX shader{(rows.Count == 1 ? "" : "s")} (the legacy format)" };
		if ( upgraded > 0 ) parts.Add( $"{upgraded} upgraded" );
		if ( notes > 0 ) parts.Add( $"{notes} upgraded with notes" );
		if ( failed > 0 ) parts.Add( $"{failed} failed" );
		if ( left > 0 && left < rows.Count ) parts.Add( $"{left} left" );
		summary.Text = string.Join( " · ", parts );

		upgradeAll.Enabled = !busy && rows.Any( r => r.CanUpgrade );
		foreach ( var row in rows ) row.UpdateButton( busy );
	}

	async Task UpgradeAll( bool overwrite )
	{
		foreach ( var row in rows.Where( r => r.CanUpgrade ).ToList() )
		{
			if ( !this.IsValid() ) return;
			await Upgrade( row, overwrite );
		}
	}

	async Task Upgrade( Row row, bool overwrite )
	{
		if ( busy ) return;
		busy = true;
		row.SetWorking();
		Refresh();

		ShaderUpgrade.UpgradeResult result;
		try
		{
			result = await ShaderUpgrade.UpgradeAsync( row.Path, overwrite );
		}
		catch ( Exception e )
		{
			result = new ShaderUpgrade.UpgradeResult( ShaderUpgrade.UpgradeKind.Failed, null, [], e.Message, $"{Path.GetFileName( row.Path )} failed: {e.Message}" );
		}

		busy = false;
		Report( row.Shown, result );
		if ( result.Kind != ShaderUpgrade.UpgradeKind.Failed ) AssetSystem.RegisterFile( row.Path );
		if ( !this.IsValid() ) return;

		row.SetResult( result );
		Refresh();
	}

	static void Report( string name, ShaderUpgrade.UpgradeResult result )
	{
		var line = $"Upgrade to Slang: {name}: {result.Message}";
		if ( result.Kind == ShaderUpgrade.UpgradeKind.Failed ) Log.Warning( line );
		else Log.Info( line );
		if ( result.Errors is not null ) Log.Trace( result.Errors );
	}

	/// <summary>A shader: its path, what its upgrade did and its Upgrade button.</summary>
	sealed class Row : Widget
	{
		readonly ShaderUpgradeWindow window;
		readonly Label status;
		readonly Label detail;
		readonly Button button;
		bool working;

		public string Path { get; }
		public string Shown { get; }
		public ShaderUpgrade.UpgradeResult Result { get; private set; }
		public bool CanUpgrade => Result is null && !working;

		public Row( ShaderUpgradeWindow window, string path, string name ) : base( null )
		{
			this.window = window;
			Path = path;
			Shown = name;

			Layout = Layout.Column();
			Layout.Margin = new Sandbox.UI.Margin( 4, 2 );

			var line = Layout.AddRow();
			line.Spacing = 8;
			line.Add( new Label( name, this ), 1 );
			status = line.Add( new Label( "", this ) );
			status.Color = Theme.TextLight;
			button = line.Add( new Button( "Upgrade", this ) );
			button.Clicked = () => _ = window.Upgrade( this, false );

			detail = Layout.Add( new Label( "", this ) );
			detail.WordWrap = true;
			detail.Color = Theme.TextLight;
			detail.Visible = false;
		}

		public void SetWorking()
		{
			working = true;
			status.Text = "upgrading…";
		}

		public void SetResult( ShaderUpgrade.UpgradeResult result )
		{
			working = false;
			Result = result;
			status.Text = result.Kind switch
			{
				ShaderUpgrade.UpgradeKind.Upgraded => "upgraded, compiles",
				ShaderUpgrade.UpgradeKind.UpgradedWithNotes => $"upgraded, compiles, {result.Notes.Count} note{(result.Notes.Count == 1 ? "" : "s")}",
				_ => "failed",
			};

			// What was dropped or stubbed, or why it failed: the converter's notes and the compile error's gist
			List<string> lines = result.Kind switch
			{
				ShaderUpgrade.UpgradeKind.Upgraded => [],
				ShaderUpgrade.UpgradeKind.UpgradedWithNotes => result.Notes.ToList(),
				_ => [result.Message],
			};
			detail.Text = string.Join( "\n", lines );
			detail.Visible = lines.Count > 0;
			detail.ToolTip = result.Errors ?? "";
		}

		public void UpdateButton( bool busy )
		{
			button.Visible = Result is null;
			button.Enabled = !busy && CanUpgrade;
		}
	}
}
