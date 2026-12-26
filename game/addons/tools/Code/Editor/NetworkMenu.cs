using Editor.Preferences;
using Sandbox.Network;
using System.Diagnostics;

namespace Editor;

/// <summary>
/// Hosting and joining games from the editor.
/// </summary>
static class NetworkMenu
{
	class SimulationSettings
	{
		/// <summary>
		/// Simulate lag by overriding latency to the specified value in ms.
		/// </summary>
		[Range( 0f, 500f ), Step( 25f )]
		public int SimulateLag
		{
			get => ConsoleSystem.GetValueInt( "net_fakelag" );
			set => ConsoleSystem.SetValue( "net_fakelag", value.ToString() );
		}

		/// <summary>
		/// Simulate packet loss as a percentage of packets lost.
		/// </summary>
		[Range( 0f, 100f ), Step( 0.5f )]
		public float SimulatePacketLoss
		{
			get => ConsoleSystem.GetValueFloat( "net_fakepacketloss" );
			set => ConsoleSystem.SetValue( "net_fakepacketloss", value.ToString() );
		}
	}

	/// <summary>
	/// Open the menu under a widget.
	/// </summary>
	public static void Open( Widget source )
	{
		var menu = new ContextMenu( source );

		AddPrivacyMenu( menu );

		menu.AddSeparator();

		var simulation = new SimulationSettings().GetSerialized();
		menu.AddWidget( new SettingRow( menu, "Lag (ms)", simulation.GetProperty( nameof( SimulationSettings.SimulateLag ) ) ) );
		menu.AddWidget( new SettingRow( menu, "Packet loss (%)", simulation.GetProperty( nameof( SimulationSettings.SimulatePacketLoss ) ) ) );

		menu.AddSeparator();

		menu.AddOption( new( "Start Hosting", "dns", EditorUtility.Network.StartHosting ) { Enabled = !EditorUtility.Network.Active } );
		menu.AddOption( new( "Disconnect", "phonelink_erase", EditorUtility.Network.Disconnect ) { Enabled = EditorUtility.Network.Active } );

		menu.AddSeparator();
		menu.AddOption( new( "Join via new instance", "connected_tv", SpawnProcess ) { Enabled = EditorUtility.Network.Hosting } );
		menu.AddOption( new( "Migrate host to new instance", "swap_horiz", MigrateHostToNewInstance ) { Enabled = EditorUtility.Network.Hosting } );

		var server = menu.AddOption( "Start dedicated server", "terminal", SpawnDedicatedServer );
		if ( !System.IO.File.Exists( DedicatedServerPath ) )
		{
			server.Enabled = false;
			server.ToolTip = $"Dedicated server executable not found at {DedicatedServerPath}";
			menu.ToolTipsVisible = true;
		}

		menu.AddSeparator();
		menu.AddOption( new( "Preferences", "tune", OpenPreferences ) );

		menu.OpenAt( source.ScreenRect.BottomLeft + new Vector2( 0, 4 ), false );
	}

	/// <summary>
	/// Who can join. The menu's title says which it is now.
	/// </summary>
	static void AddPrivacyMenu( Menu menu )
	{
		var current = EditorUtility.Network.HostPrivacy;
		var choices = EditorTypeLibrary.GetEnumDescription( typeof( LobbyPrivacy ) );
		var entry = choices.GetEntry( (long)current );
		var submenu = menu.AddMenu( $"Lobby: {entry.Title}", entry.Icon );
		submenu.ToolTipsVisible = true;

		foreach ( var choice in choices )
		{
			var privacy = (LobbyPrivacy)choice.IntegerValue;
			var option = submenu.AddOption( choice.Title, choice.Icon, () => EditorUtility.Network.HostPrivacy = privacy );
			option.ToolTip = choice.Description;
			option.Checkable = true;
			option.Checked = privacy == current;
		}
	}

	/// <summary>
	/// A setting that's changed without leaving the menu. Its name lines up with the text of the menu's options.
	/// </summary>
	sealed class SettingRow : Widget
	{
		// Where qmenu.css has an option's text start (its margin, its padding and the icon) and its box end
		const int TextLeft = 41;
		const int BoxRight = 10;

		public SettingRow( Widget parent, string title, SerializedProperty property ) : base( parent )
		{
			ToolTip = property.Description;
			FixedWidth = 340;

			Layout = Layout.Row();
			Layout.Margin = new Sandbox.UI.Margin( TextLeft, 2, BoxRight, 2 );
			Layout.Add( new Label( title ) { FixedWidth = 90 } );
			Layout.Add( ControlWidget.Create( property ), 1 );
		}

		/// <summary>
		/// A release the control doesn't use would reach the menu and close it.
		/// </summary>
		protected override void OnMouseReleased( MouseEvent e )
		{
			base.OnMouseReleased( e );
			e.Accepted = true;
		}
	}

	static void OpenPreferences()
	{
		var window = EditorPreferencesWindow.OpenEditorPreferences();
		window.SwitchPage<PageNetworking>();
	}

	static void AddUserCommandLineArgs( ProcessStartInfo startInfo, string argumentString )
	{
		if ( string.IsNullOrWhiteSpace( argumentString ) )
			return;

		foreach ( var arg in argumentString.Split( ' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
		{
			startInfo.ArgumentList.Add( arg );
		}
	}

	static string DedicatedServerPath => System.IO.Path.Combine( Environment.CurrentDirectory, OperatingSystem.IsWindows() ? "sbox-server.exe" : "sbox-server" );

	static void SpawnDedicatedServer()
	{
		using var p = new Process();
		p.StartInfo.FileName = DedicatedServerPath;
		p.StartInfo.WorkingDirectory = Environment.CurrentDirectory;

		p.StartInfo.ArgumentList.Add( "-useprojectsettings" );
		p.StartInfo.ArgumentList.Add( "+game" );
		p.StartInfo.ArgumentList.Add( Project.Current.GetProjectPath() );

		AddUserCommandLineArgs( p.StartInfo, EditorPreferences.DedicatedServerCommandLineArgs );

		try
		{
			p.Start();
		}
		catch ( System.ComponentModel.Win32Exception e )
		{
			Log.Warning( $"Could not start dedicated server: {e.Message}" );
		}
	}

	static void SpawnProcess() => LocalInstances.Spawn();

	static void MigrateHostToNewInstance() => _ = LocalInstances.MigrateHostAsync();
}
