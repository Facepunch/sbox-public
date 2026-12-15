using Sandbox.Engine;
using Sandbox.Protobuf;
using Sandbox.Services;

namespace Sandbox;

internal class AccountInformation
{
	/// <summary>
	/// A list of services that we have linked
	/// </summary>
	public static List<StreamService> Links { get; set; } = new();

	/// <summary>
	/// A list of organizations of which we're a member
	/// </summary>
	public static List<Package.Organization> Memberships { get; set; } = new();

	/// <summary>
	/// A list of our favourited games
	/// </summary>
	public static List<RemotePackage> Favourites { get; set; } = new();

	/// <summary>
	/// Current client hash (the login session cookie)
	/// </summary>
	public static string Session { get; private set; }

	/// <summary>
	/// The current logged in user's steamid
	/// </summary>
	public static long SteamId { get; private set; }

	/// <summary>
	/// The current logged in user's gamercore
	/// </summary>
	public static long Score { get; set; }

	/// <summary>
	/// The first time we've seen this user
	/// </summary>
	public static DateTimeOffset FirstSeen { get; set; }

	/// <summary>
	/// If true then this user will send us analytic data, like errors and performance metrics.
	/// </summary>
	public static bool UseAnalytics { get; set; } = true;


	static readonly object updateLock = new();
	static Task updateTask;

	// Refreshing a working session doesn't interrupt the menu.
	internal static bool IsConnecting => string.IsNullOrEmpty( Session ) && updateTask is { IsCompleted: false };

	static AccountInformation()
	{
		// start listening to backend messages
		Sandbox.Services.Messaging.OnMessage += OnMessageFromBackend;
	}

	/// <summary>
	/// Refresh the Steam-backed login and publish account information on the engine thread.
	/// Concurrent callers wait for the complete update, including the new session credentials.
	/// A failed refresh retains the current account; only a failed initial login enters offline mode.
	/// </summary>
	public static Task Update()
	{
		lock ( updateLock )
		{
			if ( updateTask is { IsCompleted: false } ) return updateTask;
			return updateTask = UpdateCore();
		}
	}

	private static async Task UpdateCore()
	{
		await MainThread.Wait();

		// Keep the existing session while login is pending so other requests can join recovery.
		var login = await Api.GetAccountInformation();

		if ( login.Id == 0 )
		{
			if ( SteamId != 0 && !string.IsNullOrEmpty( Session ) )
			{
				Log.Warning( "Failed to refresh account information - keeping the existing session." );
				return;
			}

			Log.Warning( "Failed to retrieve account information - starting in offline mode.." );
			Session = null;
			Ai.Credits = null;
			Api.StartOffline();
			return;
		}

		NativeErrorReporter.SetTag( "session_id", login.Session );
		NativeErrorReporter.SetTag( "launch_guid", Api.LaunchGuid );

		var aiCredits = Ai.CreditBalance.FromDto( login.AiCredits );
		Ai.Credits = SteamId == login.Id ? aiCredits ?? Ai.Credits : aiCredits;
		var firstLogin = SteamId != login.Id || string.IsNullOrEmpty( Session );
		SteamId = login.Id;
		Session = login.Session;

		Links = login.Links?.Select( x => (StreamService)x ).ToList() ?? new();
		Favourites = login.Favourites?.Select( x => RemotePackage.FromDto( x ) ).ToList() ?? new();
		Memberships = login.Memberships?.Select( x => Package.Organization.FromDto( x ) ).ToList() ?? new();
		Score = login.Player?.Score ?? 0;
		FirstSeen = login.FirstSeen;
		UseAnalytics = login.UseAnalytics;
		Api.Activity.ReportRunStart();

		Avatar.OnLogin( login.AvatarJson, firstLogin );

		foreach ( var favourite in Favourites )
		{
			Package.Cache( favourite, true );
		}

		IMenuDll.Current?.RunEvent( "menu.home.rebuild" );
		IToolsDll.Current?.RunEvent( "account.update" );
	}

	/// <summary>
	/// Helper - return true if Current.Favourites contains us
	/// </summary>
	internal static bool IsFavourite( string fullIdent )
	{
		return Favourites?.Any( x => x.FullIdent == fullIdent ) ?? false;
	}

	/// <summary>
	/// Returns true if a user is a member of this organization
	/// </summary>
	internal static bool HasOrganization( string ident )
	{
		return Memberships?.Any( x => x.Ident == ident ) ?? false;
	}

	/// <summary>
	/// Returns a URL in which users have the ability to upload files (but not the ability to list or download files).
	/// This is used so users can upload files to our blob storage, and give us the filename - rather than uploading big
	/// ass files to our api.
	/// </summary>
	internal static ValueTask<string> GetUploadEndPointAsync( string filename )
	{
		// todo - get this from the backend
		return ValueTask.FromResult( $"https://facepunchuploads.blob.core.windows.net/file-uploads/{filename}?sv=2020-08-04&ss=b&srt=sco&sp=wtfx&se=2092-01-21T21:32:34Z&st=2022-01-21T13:32:34Z&spr=https&sig=VbM%2B6DUoagd4%2FY3kSX3Zif%2BvkBpkcgjZX8uCRkF%2F1XI%3D" );
	}

	private static async void OnMessageFromBackend( Messaging.Message msg )
	{
		if ( msg.Data is ClientMsg.AccountEdited accountMsg )
		{
			Log.Info( "Account information has changed.. refreshing.." );
			await Update();
		}
	}
}
