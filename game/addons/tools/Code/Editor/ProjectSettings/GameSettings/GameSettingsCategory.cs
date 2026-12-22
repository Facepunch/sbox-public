using Sandbox.DataModel;

namespace Editor.ProjectSettingPages;

/// <summary>
/// The settings players pick when they set up a new game of this one, saved to ProjectSettings/GameSettings.config.
/// </summary>
[Title( "Game Settings" ), Icon( "tune" )]
internal sealed class GameSettingsCategory : ProjectSettingsWindow.Category
{
	GameSettingsConfig config;
	Widget list;
	List<GameSetting> convars;

	/// <summary>
	/// The names of the convars marked <see cref="ConVarFlags.GameSetting"/> in the loaded code.
	/// </summary>
	internal HashSet<string> KnownConVars { get; private set; }

	List<GameSetting> Settings => config.Settings;

	public override void OnInit( Project project )
	{
		config = EditorUtility.LoadProjectSettings<GameSettingsConfig>( GameSettingsConfig.FileName );
		FindConVars();

		BodyLayout.Add( new InformationBox( "Settings players pick when they start a new game. Each one sets a convar when the game starts. "
			+ "A protected convar needs <b>ConVarFlags.GameSetting</b>. Settings in a group get their own tab, the rest go with the map and server settings." ) );

		list = new Widget( null );
		list.Layout = Layout.Column();
		list.Layout.Margin = 2;
		list.Layout.Spacing = 2;
		list.OnPaintOverride += () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.ControlBackground.WithAlpha( 0.5f ) );
			Paint.DrawRect( list.LocalRect );
			return true;
		};

		BodyLayout.Add( list );

		UpdateList();
	}

	void FindConVars()
	{
		convars = EditorUtility.GetGameSettingConVars();
		KnownConVars = convars.Select( x => x.Name ).ToHashSet( StringComparer.OrdinalIgnoreCase );
	}

	[EditorEvent.Hotload]
	void OnHotload()
	{
		FindConVars();
		UpdateList();
	}

	/// <summary>
	/// The group a setting is listed under.
	/// </summary>
	static string GroupOf( GameSetting setting ) => GameSetting.IsGeneralGroup( setting.Group ) ? "General" : setting.Group;

	internal void UpdateList()
	{
		using var _ = SuspendUpdates.For( list );
		list.Layout.Clear( true );

		foreach ( var group in Settings.GroupBy( GroupOf, StringComparer.OrdinalIgnoreCase ) )
		{
			var category = list.Layout.Add( new CollapsibleCategory( null, group.Key ) );
			category.StateCookieName = $"gamesettingspage.category.{group.Key}";

			foreach ( var setting in group )
			{
				category.Container.Layout.Add( new GameSettingRow( setting, this ) );
			}
		}

		list.Layout.AddSpacingCell( 2 );

		var footer = list.Layout.AddRow();
		footer.Margin = new( 4, 1, 4, 3 );
		footer.Spacing = 4;
		footer.AddStretchCell();

		var add = footer.Add( new Button.Primary( "Add Setting", "add" ) );
		add.Clicked = () =>
		{
			var setting = new GameSetting { Title = "New Setting", Group = Settings.LastOrDefault()?.Group, Type = GameSetting.Kind.Toggle, Default = "0" };
			Add( setting );
			GameSettingRow.ShowEditor( setting, this );
		};

		var missing = convars
			.Where( x => !Settings.Any( s => string.Equals( s.Name, x.Name, StringComparison.OrdinalIgnoreCase ) ) )
			.ToList();

		var fromCode = footer.Add( new Button( "Add From Code", "code" ) );
		fromCode.Enabled = missing.Count > 0;
		fromCode.ToolTip = missing.Count > 0 ? "Add a convar marked ConVarFlags.GameSetting" : "Every convar marked ConVarFlags.GameSetting is already here";
		fromCode.Clicked = () =>
		{
			var menu = new ContextMenu( fromCode );
			menu.AddOption( $"Add All ({missing.Count})", "playlist_add", () => AddRange( missing ) );
			menu.AddSeparator();

			foreach ( var setting in missing )
			{
				menu.AddOption( $"{setting.Title} ({setting.Name})", "add", () => Add( setting ) );
			}

			menu.OpenAtCursor();
		};
	}

	internal void Add( GameSetting setting ) => AddRange( [setting] );

	void AddRange( IEnumerable<GameSetting> settings )
	{
		Settings.AddRange( settings );
		Changed();
	}

	internal void Remove( GameSetting setting )
	{
		Settings.Remove( setting );
		Changed();
	}

	/// <summary>
	/// Swap a setting with the next one in its group, before it (-1) or after it (1).
	/// </summary>
	internal void Move( GameSetting setting, int direction )
	{
		var index = Settings.IndexOf( setting );
		var other = index + direction;

		while ( other >= 0 && other < Settings.Count && !SameGroup( Settings[other], setting ) )
			other += direction;

		if ( index < 0 || other < 0 || other >= Settings.Count )
			return;

		(Settings[index], Settings[other]) = (Settings[other], Settings[index]);
		Changed();
	}

	static bool SameGroup( GameSetting a, GameSetting b ) => string.Equals( GroupOf( a ), GroupOf( b ), StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// Mark the page changed and redraw the list. <paramref name="rebuild"/> remakes the rows too, for changes that
	/// move a setting or change what's offered under Add From Code.
	/// </summary>
	internal void Changed( bool rebuild = true )
	{
		if ( rebuild ) UpdateList();
		else list.Update();

		StateHasChanged();
	}

	public override void OnSave()
	{
		EditorUtility.SaveProjectSettings( config, GameSettingsConfig.FileName );
		base.OnSave();
	}
}
