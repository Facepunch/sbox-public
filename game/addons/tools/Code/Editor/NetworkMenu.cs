using Editor.Preferences;
using Sandbox.Network;
using System.Diagnostics;

namespace Editor;

/// <summary>
/// Hosting and joining games from the editor.
/// </summary>
static class NetworkMenu
{
	class LobbySettings
	{
		/// <summary>
		/// Who can join this lobby?
		/// </summary>
		public LobbyPrivacy LobbyPrivacy
		{
			get => EditorUtility.Network.HostPrivacy;
			set => EditorUtility.Network.HostPrivacy = value;
		}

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

		{
			var widget = new Widget( menu );
			widget.OnPaintOverride = () =>
			{
				Paint.SetBrushAndPen( Theme.WidgetBackground.WithAlpha( 0.5f ) );
				Paint.DrawRect( widget.LocalRect.Shrink( 2f ), 2f );
				return true;
			};

			var cs = new ControlSheet();
			var settings = new LobbySettings();
			var settingsSo = settings.GetSerialized();

			cs.AddRow( settingsSo.GetProperty( nameof( LobbySettings.LobbyPrivacy ) ) );
			cs.AddRow( settingsSo.GetProperty( nameof( LobbySettings.SimulateLag ) ) );
			cs.AddRow( settingsSo.GetProperty( nameof( LobbySettings.SimulatePacketLoss ) ) );

			widget.Layout = cs;
			widget.Layout.Margin = 8;
			widget.FixedWidth = 500;

			menu.AddWidget( widget );
		}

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
