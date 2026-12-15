using Sandbox;
using Sandbox.DataModel;
using Sandbox.Modals;
using Sandbox.Network;
using Sandbox.UI;
using MenuProject.Settings;

namespace MenuProject.Platform;

/// <summary>
/// Setting up a new game of a package before starting it - where, who can join, and the game's own
/// settings. Starts from what you picked last time for it, and remembers what you start with. Each
/// choice is a <see cref="SettingItem"/>, so the setup view draws them with the settings page's own
/// rows (SettingsRow) - the map's the one it draws itself.
/// </summary>
public sealed partial class GameSetup
{
	public Package Package { get; }

	string selectedMap;

	/// <summary>
	/// Where it starts - a Workshop item ID, a map's package ident, or a scene's path.
	/// </summary>
	public string Map
	{
		get => selectedMap;
		set
		{
			if ( selectedMap == value ) return;
			selectedMap = value;
			_ = ResolveMap( value );
		}
	}

	/// <summary>
	/// The map's name to show - its package's title or its scene's, once it's looked up.
	/// </summary>
	public string MapTitle { get; private set; }

	/// <summary>
	/// A picture of the map, once it's looked up - null if it hasn't got one.
	/// </summary>
	public Texture MapThumb { get; private set; }

	public SettingItem ServerNameItem { get; }
	public SettingItem PrivacyItem { get; }
	public SettingItem PasswordItem { get; }
	public SettingItem PlayersItem { get; }

	/// <summary>
	/// The game's own settings, each with its row.
	/// </summary>
	readonly List<(GameSetting Setting, SettingItem Item)> GameItems = new();

	public string ServerName => ServerNameItem.Value?.ToString();
	public LobbyPrivacy Privacy => PrivacyItem.As<LobbyPrivacy>();
	public string Password => PasswordItem.Value?.ToString();
	public int MaxPlayers => (int)PlayersItem.FloatValue;

	/// <summary>
	/// The smallest supported server size, within the game's valid player range.
	/// </summary>
	public int MinPlayerCount => Math.Clamp( Package.Info.MinPlayers, 1, MaxPlayerCount );

	/// <summary>
	/// The game's maximum server size, with at least one player slot.
	/// </summary>
	public int MaxPlayerCount => Math.Max( 1, Package.Info.MaxPlayers );

	public bool IsMultiplayer => Package.Tags.Contains( "multiplayer" ) || Package.Info.MaxPlayers > 1;

	/// <summary>
	/// Keeps the server's slots from going below the party - its lowest raised to the party's size (as far as the game
	/// goes), and the slots with it. Call it as the party changes.
	/// </summary>
	public void FitParty()
	{
		var min = Math.Clamp( Math.Max( MinPlayerCount, PlayerModes.PartySize ), 1, MaxPlayerCount );
		if ( PlayersItem.Min != min ) PlayersItem.Min = min;
		if ( PlayersItem.FloatValue < min ) PlayersItem.Value = (float)min;
	}

	/// <summary>
	/// A player count to pick - only when the game lets it be more than one number.
	/// </summary>
	public bool HasPlayerRange => MinPlayerCount != MaxPlayerCount;

	public bool NeedsMap => Package.Info.NeedsMap || string.Equals( Package.Info.LaunchMode, "launcher", StringComparison.OrdinalIgnoreCase );

	string CookieName => CookieNameOf( Package.FullIdent );

	static string DefaultServerName => $"{Sandbox.Utility.Steam.PersonaName}'s game";

	/// <summary>
	/// Past this many choices they go in a dropdown rather than side by side.
	/// </summary>
	const int MaxSideBySide = 4;

	static readonly List<Option> OffOn = [new( "#menu.games.off", false ), new( "#menu.games.on", true )];

	/// <summary>
	/// Start from the supplied setup, or restore the player's previous choices for this game.
	/// </summary>
	public GameSetup( Package package, CreateGameResults? initialSettings = null )
	{
		Package = package;

		// What was picked last time, or the defaults - then made sense of, in case the game's changed since
		var saved = initialSettings ?? GetInitialSettings( package );

		var serverName = string.IsNullOrEmpty( saved.ServerName ) ? DefaultServerName : saved.ServerName;
		var players = Math.Clamp( saved.MaxPlayers, MinPlayerCount, MaxPlayerCount );

		ServerNameItem = Loaded( new SettingItem
		{
			Id = "server.name",
			Title = "#menu.games.name",
			Kind = SettingKind.Custom,
			CreateControl = TextControl,
			Read = () => serverName
		} );

		PrivacyItem = Loaded( new SettingItem
		{
			Id = "server.privacy",
			Title = "#menu.games.who_can_join",
			Options = Enum.GetValues<LobbyPrivacy>().Select( x => new Option( TitleOf( x ), x ) { Icon = IconOf( x ) } ).ToList(),
			Read = () => saved.Privacy
		} );

		PasswordItem = Loaded( new SettingItem
		{
			Id = "server.password",
			Title = "#menu.games.password",
			Kind = SettingKind.Custom,
			CreateControl = TextControl,
			Read = () => saved.Password ?? ""
		} );

		PlayersItem = Loaded( new SettingItem
		{
			Id = "server.players",
			Title = "#menu.games.max_players",
			Kind = SettingKind.Slider,
			Min = MinPlayerCount,
			Max = MaxPlayerCount,
			Step = 1,
			NumberFormat = "0",
			Read = () => (float)players
		} );

		var values = new Dictionary<string, string>( saved.GameSettings ?? new(), StringComparer.OrdinalIgnoreCase );

		foreach ( var setting in MenuUtility.GetGameSettings( package.FullIdent, MenuUtility.KnownWorkshopId( package ) ) ?? [] )
		{
			values.TryGetValue( setting.Name, out var value );
			GameItems.Add( (setting, ItemFor( setting, value )) );
		}

		Map = saved.Map ?? package.Info.DefaultMap;
	}

	static SettingItem Loaded( SettingItem item )
	{
		item.Revert();
		return item;
	}

	/// <summary>
	/// A game setting's row - an on and off, a slider, its choices side by side (a dropdown past a few), or something
	/// to type in. Starting from what it was last time, or the game's default.
	/// </summary>
	static SettingItem ItemFor( GameSetting setting, string value )
	{
		var title = string.IsNullOrEmpty( setting.Title ) ? setting.Name : setting.Title;
		value ??= setting.Default ?? "";

		switch ( setting.Type )
		{
			case GameSetting.Kind.Toggle:
				return Loaded( new SettingItem { Id = setting.Name, Title = title, Options = OffOn, Read = () => value.ToBool() } );

			case GameSetting.Kind.Number:
				return Loaded( new SettingItem
				{
					Id = setting.Name,
					Title = title,
					Kind = SettingKind.Slider,
					Min = setting.Min,
					Max = setting.Max,
					Step = setting.Step,
					Read = () => value.ToFloat()
				} );

			case GameSetting.Kind.Choice when setting.Options is { Count: > 0 } options:
				var picked = options.FirstOrDefault( x => string.Equals( x.Value, value, StringComparison.OrdinalIgnoreCase ) ) ?? options[0];

				return Loaded( new SettingItem
				{
					Id = setting.Name,
					Title = title,
					Kind = options.Count <= MaxSideBySide ? SettingKind.Options : SettingKind.Dropdown,
					Options = options.Select( x => new Option( string.IsNullOrEmpty( x.Title ) ? x.Value : x.Title, x.Value ) { Icon = x.Icon } ).ToList(),
					Read = () => picked.Value
				} );

			default:
				return Loaded( new SettingItem { Id = setting.Name, Title = title, Kind = SettingKind.Custom, CreateControl = TextControl, Read = () => value } );
		}
	}

	/// <summary>
	/// Something to type in, for a row - the settings page has no need of one of its own.
	/// </summary>
	static Panel TextControl( SettingItem item )
	{
		var entry = new TextEntry { Text = item.Value?.ToString() ?? "" };
		entry.OnTextEdited = x => item.Value = x;
		return entry;
	}

	/// <summary>
	/// Just the rows of one group of the game's settings - null or "General" for the ungrouped ones - in the game's order.
	/// </summary>
	public IEnumerable<SettingItem> ItemsIn( string group ) => GameItems
		.Where( x => GameSetting.IsGeneralGroup( group ) ? GameSetting.IsGeneralGroup( x.Setting.Group ) : string.Equals( x.Setting.Group, group, StringComparison.OrdinalIgnoreCase ) )
		.Select( x => x.Item );

	/// <summary>
	/// Recreate just the game's rows in this section as if there were no saved values.
	/// </summary>
	public void RestoreDefaults( SettingItem[] items )
	{
		for ( int i = 0; i < GameItems.Count; i++ )
		{
			var (setting, item) = GameItems[i];
			if ( items.Contains( item ) )
				GameItems[i] = (setting, ItemFor( setting, null ));
		}
	}

	/// <summary>
	/// The groups the game puts its settings in, other than the general one, in the order they first come up.
	/// </summary>
	public IEnumerable<string> OtherGroups => GameItems
		.Select( x => x.Setting.Group )
		.Where( x => !GameSetting.IsGeneralGroup( x ) )
		.Distinct( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A row's value as the text the game gets - a 1 or 0 for an on and off (bool and int convars both take it), a number
	/// without trailing noise.
	/// </summary>
	static string ToText( SettingItem item )
	{
		if ( item.Options == OffOn )
			return item.As<bool>() ? "1" : "0";

		if ( item.Kind == SettingKind.Slider )
			return item.FloatValue.ToString( System.Globalization.CultureInfo.InvariantCulture );

		return item.Value?.ToString() ?? "";
	}

	static string TitleOf( LobbyPrivacy privacy ) => privacy switch
	{
		LobbyPrivacy.Public => "#menu.workshop.public",
		LobbyPrivacy.Private => "#menu.workshop.private",
		_ => "#menu.games.friends_only"
	};

	static string IconOf( LobbyPrivacy privacy ) => privacy switch
	{
		LobbyPrivacy.Public => "public",
		LobbyPrivacy.Private => "lock",
		_ => "people"
	};

	/// <summary>
	/// Looks up the selected map's name and picture. A map picked by identifier is swapped for the Workshop item
	/// it's published as.
	/// </summary>
	async Task ResolveMap( string map )
	{
		MapTitle = string.IsNullOrWhiteSpace( map ) ? "#menu.games.default_map" : map.Contains( '/' ) ? System.IO.Path.GetFileNameWithoutExtension( map ) : map;
		MapThumb = null;

		var details = await MenuUtility.LookupMapAsync( map );
		if ( Map != map ) return;

		selectedMap = details.Map;
		MapTitle = details.Title ?? MapTitle;
		MapThumb = details.Thumbnail ?? (details.Thumb is null ? null : Texture.Load( details.Thumb ));
	}

	/// <summary>
	/// Everything picked, remembered for next time.
	/// </summary>
	public CreateGameResults Finish()
	{
		var results = new CreateGameResults
		{
			Map = Map,
			MaxPlayers = MaxPlayers,
			ServerName = ServerName,
			Privacy = Privacy,
			Password = Password,
			GameSettings = GameItems.ToDictionary( x => x.Setting.Name, x => ToText( x.Item ) ),
		};

		Game.Cookies.Set( CookieName, results );
		return results;
	}
}
