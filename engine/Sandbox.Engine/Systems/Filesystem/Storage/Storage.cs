using Sandbox.Services;

namespace Sandbox;

/// <summary>
/// Manages local storage entries and Steam Workshop content.
/// </summary>
public static partial class Storage
{
	/// <summary>
	/// Genre tags offered when publishing and browsing Workshop games.
	/// </summary>
	internal static IReadOnlyList<string> GameTags { get; } = ["Action", "Adventure", "Arcade", "Building", "Casual", "Competitive", "Cozy", "Exploration", "Horror", "Idle", "Party", "Physics", "Platformer", "Puzzle", "Racing", "Roguelike", "Roleplay", "Sandbox", "Shooter", "Simulation", "Social", "Sports", "Strategy", "Survival", "Tycoon"];

	/// <summary>
	/// The Steam Community page for a Workshop item ID.
	/// </summary>
	internal static string GetWorkshopUrl( ulong id ) => FormattableString.Invariant( $"https://steamcommunity.com/sharedfiles/filedetails/?id={id}" );

	const string WorkshopUriPrefix = "workshop://";

	/// <summary>
	/// A Workshop item's URI: <c>workshop://{id}</c>.
	/// </summary>
	internal static string GetWorkshopUri( ulong id ) => WorkshopUriPrefix + id;

	/// <summary>
	/// The item a <c>workshop://{id}</c> URI names.
	/// </summary>
	internal static bool TryParseWorkshopUri( string uri, out ulong id )
	{
		id = 0;
		return uri?.StartsWith( WorkshopUriPrefix, StringComparison.Ordinal ) == true && ulong.TryParse( uri[WorkshopUriPrefix.Length..], out id ) && id != 0;
	}

	internal const int MaxPreviewBytes = 1024 * 1024;

	/// <summary>
	/// Encodes a Workshop preview as JPEG, lowering quality until it fits Steam's upload limit.
	/// </summary>
	internal static byte[] EncodePreviewJpeg( Bitmap bitmap )
	{
		using var resized = bitmap.Width > 1920
			? bitmap.Resize( 1920, Math.Max( 1, (int)(bitmap.Height * (1920f / bitmap.Width)) ) )
			: null;
		var preview = resized ?? bitmap;

		for ( var quality = 90; quality >= 40; quality -= 10 )
		{
			var jpg = preview.ToJpg( quality );
			if ( jpg.Length < MaxPreviewBytes ) return jpg;
		}

		return null;
	}

	/// <summary>
	/// Ask the backend which item an ident is linked to. 0 if there isn't one, or we couldn't ask.
	/// </summary>
	internal static async Task<ulong> LookupAsync( string ident )
	{
		if ( string.IsNullOrWhiteSpace( ident ) ) return 0;
		if ( Backend.Workshop is null ) return 0;

		try
		{
			var result = await Backend.Workshop.Lookup( ident );
			return result.WorkshopId;
		}
		catch ( Exception e ) when ( e is System.Net.Http.HttpRequestException or TaskCanceledException or Refit.ApiException )
		{
			return 0;
		}
	}

	/// <summary>
	/// Create a new storage entry of the given type.
	/// </summary>
	/// <param name="type">A name to categorize this type as. For example "dupe" or "save"</param>
	/// <returns>A new Entry</returns>
	public static Entry CreateEntry( string type )
	{
		return new Entry( type );
	}

	/// <summary>
	/// Create a storage entry from an existing filesystem. This is used when downloading workshop entries.
	/// </summary>
	internal static Entry CreateEntryFromFileSystem( BaseFileSystem fs )
	{
		try
		{
			return new Entry( fs );
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, "Exception when creating StorageContent from workshop" );
			return null;
		}
	}

	/// <summary>
	/// This is what is saved to the .meta file
	/// </summary>
	internal class StorageMeta
	{
		public string Id { get; set; }
		public string Type { get; set; }
		public DateTimeOffset Timestamp { get; set; }
		public Dictionary<string, string> Meta { get; set; }
	}

	/// <summary>
	/// This matches ERemoteStoragePublishedFileVisibility in native
	/// </summary>
	[Expose]
	public enum Visibility
	{
		[Title( "Public" ), Icon( "public" ), Description( "Anyone can find it" )]
		Public = 0,

		[Title( "Friends Only" ), Icon( "group" ), Description( "Only your Steam friends can see or download it" )]
		FriendsOnly = 1,

		[Title( "Private" ), Icon( "lock" ), Description( "Only you can see or download it" )]
		Private = 2,

		[Title( "Unlisted" ), Icon( "link" ), Description( "Anyone can download it, but it isn't listed" )]
		Unlisted = 3,
	}

}

