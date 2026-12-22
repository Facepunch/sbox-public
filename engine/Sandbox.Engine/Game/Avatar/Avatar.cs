namespace Sandbox;

internal static class Avatar
{
	const string DefaultAvatar = "{\"Items\":[{\"id\":1939743225,\"t\":null},{\"id\":-1925751926,\"t\":0.9444444},{\"id\":226909407,\"t\":null},{\"id\":1594058106,\"t\":null},{\"id\":1772984322,\"t\":null},{\"id\":-791583293,\"t\":null},{\"id\":-1688334362,\"t\":null}],\"Height\":1}";

	[ConVar( "avatar", ConVarFlags.Saved | ConVarFlags.UserInfo | ConVarFlags.Protected )]
	public static string AvatarJson { get; set; } = DefaultAvatar;

	/// <summary>
	/// The local avatar has not reached the backend yet. Saved so an offline edit survives a restart.
	/// </summary>
	[ConVar( "avatar_pending", ConVarFlags.Saved | ConVarFlags.Protected )]
	static bool Pending { get; set; }

	static bool syncing;

	internal static void Save( string json )
	{
		AvatarJson = json;
		Pending = true;
		Sync();
	}

	internal static void OnLogin( string json, bool firstLogin )
	{
		if ( Pending ) Sync();
		else if ( firstLogin && !string.IsNullOrWhiteSpace( json ) )
			AvatarJson = json;
	}

	static void Sync()
	{
		if ( string.IsNullOrEmpty( AccountInformation.Session ) ) return;

		var user = AccountInformation.SteamId;
		if ( user == 0 || user != (long)Utility.Steam.SteamId ) return;

		_ = SyncAsync( async json =>
		{
			await Backend.Storage.Set( user, "facepunch.avatar", "avatar.active", "0", json );
			await Backend.Storage.Set( user, "facepunch.avatar", "avatars", "0", json );
		} );
	}

	internal static async Task SyncAsync( Func<string, Task> upload )
	{
		if ( syncing ) return;

		syncing = true;
		try
		{
			while ( Pending )
			{
				var json = AvatarJson;
				await upload( json );
				Pending = AvatarJson != json;
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, "Couldn't sync avatar, will retry on reconnect" );
		}
		finally
		{
			syncing = false;
		}
	}
}
