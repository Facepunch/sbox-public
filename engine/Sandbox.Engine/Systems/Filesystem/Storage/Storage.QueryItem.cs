using Sandbox.Services.Players;
using Sandbox.SteamApi;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Sandbox;

public static partial class Storage
{
	/// <summary>
	/// An item on the Steam Workshop - a map, a game, someone's saved dupe - as the Workshop describes it. Read straight
	/// from Steam's answer to a query.
	/// </summary>
	public class QueryItem : IJsonOnDeserialized
	{
		// Only set on startup addons recovered from disk. Never stored in the Steam details cache.
		internal string InstalledAddonFolder { get; init; }

		/// <summary>
		/// The item's Workshop id - what it's known by
		/// </summary>
		public ulong Id { get; set; }

		/// <summary>
		/// The title on the Workshop page.
		/// </summary>
		public string Title { get; set; }

		/// <summary>
		/// The Workshop description in Steam BBCode.
		/// </summary>
		public string Description { get; set; }

		/// <summary>
		/// What this is
		/// </summary>
		[JsonInclude]
		internal WorkshopFileType FileType { get; init; }

		/// <summary>
		/// Texture path for the main preview. Steam supplies a Workshop handle or a fallback URL.
		/// </summary>
		public string Preview { get; set; }

		/// <summary>
		/// Texture path for the item's main preview.
		/// </summary>
		[JsonIgnore]
		public string Thumbnail => Preview;

		/// <summary>
		/// URL supplied by Steam for publishers that need the original preview image.
		/// </summary>
		[JsonIgnore]
		internal string PreviewUrl { get; private set; }

		/// <summary>
		/// Steam Remote Storage handle for the item's main preview image.
		/// </summary>
		public ulong PreviewHandle { get; init; }

		void IJsonOnDeserialized.OnDeserialized()
		{
			Tags ??= [];
			KeyValues ??= new();

			PreviewUrl = Preview;
			if ( Id is not (0 or ulong.MaxValue) && PreviewHandle is not (0 or ulong.MaxValue) )
				Preview = $"workshop://{Id}/thumb";
		}

		/// <summary>
		/// Whether Steam accepted the item for use in the game.
		/// </summary>
		public bool Accepted { get; set; }

		/// <summary>
		/// Steam Remote Storage handle for the item's primary file.
		/// </summary>
		public ulong FileHandle { get; set; }

		/// <summary>
		/// Filename supplied by Steam for the item's primary file.
		/// </summary>
		public string Filename { get; set; }

		/// <summary>
		/// URL supplied by Steam for items that link to external content.
		/// </summary>
		public string Url { get; set; }

		/// <summary>
		/// How many images and videos it has besides its preview image
		/// </summary>
		public int AdditionalPreviews { get; init; }

		/// <summary>
		/// The images and videos on its page besides its preview image, in the order they're shown there
		/// </summary>
		[JsonInclude]
		internal IReadOnlyList<ItemPreview> Previews { get; init; } = Array.Empty<ItemPreview>();

		/// <summary>
		/// Additional images in the order they appear on the Workshop page.
		/// </summary>
		[JsonIgnore]
		public IReadOnlyList<string> Images => field ??= PreviewUrls( PreviewType.Image );

		/// <summary>
		/// YouTube video IDs in the order they appear on the Workshop page.
		/// </summary>
		[JsonIgnore]
		public IReadOnlyList<string> YouTubeVideos => field ??= PreviewUrls( PreviewType.YouTubeVideo );

		IReadOnlyList<string> PreviewUrls( PreviewType type ) => Previews
			.Where( x => x.Type == type && !string.IsNullOrEmpty( x.Url ) )
			.Select( x => x.Url )
			.ToImmutableArray();

		/// <summary>
		/// Does its page have any images - its preview, or others added to it
		/// </summary>
		public bool HasImages => !string.IsNullOrEmpty( Preview ) || AdditionalPreviews > 0;

		/// <summary>
		/// Who published it
		/// </summary>
		public Profile Owner { get; set; }

		/// <summary>
		/// Steam ID of the item's publisher.
		/// </summary>
		[JsonIgnore]
		public long OwnerId => Owner?.Id.Value ?? 0;

		/// <summary>
		/// The publisher's display name, when available.
		/// </summary>
		[JsonIgnore]
		public string OwnerName
		{
			get
			{
				if ( Owner is null ) return null;

				// The friends cache receives persona changes while the query result is on screen.
				// Publisher credits reflect public Workshop metadata rather than live player/social UI,
				// so use the unmasked persona name even when Streamer Mode is enabled.
				var livePersonaName = ThreadSafe.IsMainThread && SteamFriends.IsInstalled
					? new Friend( Owner.Id.ValueUnsigned ).PersonaName
					: null;

				return ResolveOwnerName( Owner, livePersonaName );
			}
		}

		internal static string ResolveOwnerName( Profile owner, string livePersonaName )
		{
			if ( owner is null ) return null;

			if ( livePersonaName is { Length: > 0 } current && current != "[unknown]" )
				return current;

			return owner.RawName is { Length: > 0 } name && name != "[unknown]" ? name : null;
		}

		/// <summary>
		/// How big its files are, in bytes
		/// </summary>
		public ulong Size { get; set; }

		/// <summary>
		/// Number of upvotes.
		/// </summary>
		public int VotesUp { get; set; }

		/// <summary>
		/// Number of downvotes.
		/// </summary>
		public int VotesDown { get; set; }

		/// <summary>
		/// Steam's score for it, from its votes - 0 to 1
		/// </summary>
		public float Score { get; set; }

		/// <summary>
		/// How many people are subscribed to it
		/// </summary>
		[JsonPropertyName( "NumSubscriptions" )]
		public long Subscriptions { get; init; }

		/// <summary>
		/// Number of comments on the Workshop item.
		/// </summary>
		[JsonPropertyName( "NumComments" )]
		public long Comments { get; init; }

		/// <summary>
		/// Current favorites.
		/// </summary>
		[JsonPropertyName( "NumFavorites" )]
		public ulong Favorites { get; init; }

		/// <summary>
		/// Current followers.
		/// </summary>
		[JsonPropertyName( "NumFollowers" )]
		public ulong Followers { get; init; }

		/// <summary>
		/// Distinct users who have subscribed to the item.
		/// </summary>
		[JsonPropertyName( "NumUniqueSubscriptions" )]
		public ulong UniqueSubscriptions { get; init; }

		/// <summary>
		/// Distinct users who have favorited the item.
		/// </summary>
		[JsonPropertyName( "NumUniqueFavorites" )]
		public ulong UniqueFavorites { get; init; }

		/// <summary>
		/// Distinct users who have followed the item.
		/// </summary>
		[JsonPropertyName( "NumUniqueFollowers" )]
		public ulong UniqueFollowers { get; init; }

		/// <summary>
		/// Unique views of the item's Steam Workshop page.
		/// </summary>
		[JsonPropertyName( "NumUniqueWebsiteViews" )]
		public ulong UniqueWebsiteViews { get; init; }

		/// <summary>
		/// Number of times users have reported the item to Steam.
		/// </summary>
		public ulong ReportScore { get; init; }

		/// <summary>
		/// Total seconds played across all players.
		/// </summary>
		[JsonPropertyName( "NumSecondsPlayed" )]
		public ulong SecondsPlayed { get; init; }

		/// <summary>
		/// Total play sessions across all players.
		/// </summary>
		[JsonPropertyName( "NumPlaytimeSessions" )]
		public ulong PlaytimeSessions { get; init; }

		/// <summary>
		/// Seconds played across all players in the last 30 days.
		/// </summary>
		[JsonPropertyName( "NumSecondsPlayedDuringTimePeriod" )]
		public ulong SecondsPlayedLast30Days { get; init; }

		/// <summary>
		/// Play sessions across all players in the last 30 days.
		/// </summary>
		[JsonPropertyName( "NumPlaytimeSessionsDuringTimePeriod" )]
		public ulong PlaytimeSessionsLast30Days { get; init; }

		/// <summary>
		/// When the item was published.
		/// </summary>
		[JsonConverter( typeof( UnixTimestampConverter ) )]
		public DateTimeOffset Created { get; set; }

		/// <summary>
		/// When the item was last updated.
		/// </summary>
		[JsonConverter( typeof( UnixTimestampConverter ) )]
		public DateTimeOffset Updated { get; set; }

		/// <summary>
		/// Tags on the Workshop item.
		/// </summary>
		public List<string> Tags { get; set; } = [];

		/// <summary>
		/// Required Workshop items. Null if Steam couldn't return the dependency list.
		/// </summary>
		public IReadOnlyList<ulong> Children { get; init => field = value?.ToImmutableArray(); }

		/// <summary>
		/// Key-value tags supplied by the publisher.
		/// </summary>
		public Dictionary<string, string> KeyValues { get; set; } = new();

		/// <summary>
		/// Whatever its publisher put in its metadata
		/// </summary>
		public string Metadata
		{
			get;
			set
			{
				field = value;
				meta = null;
			}
		}

		/// <summary>
		/// Who can see the Workshop item.
		/// </summary>
		public int Visibility { get; set; }

		/// <summary>
		/// Whether Steam has banned the item.
		/// </summary>
		public bool Banned { get; set; }

		/// <summary>
		/// Its page on the Steam Workshop
		/// </summary>
		[JsonIgnore]
		public string WorkshopUrl => GetWorkshopUrl( Id );

		/// <summary>
		/// The package it's the files of (org.ident), or null. Only while packages are still found through the
		/// backend - an item is known by its <see cref="Id"/>.
		/// </summary>
		public string PackageIdent => KeyValues.GetValueOrDefault( "package" );

		/// <summary>
		/// A value its Steam metadata carries from the published meta - for a game, what's needed before it's downloaded,
		/// like its <c>LaunchMode</c> and <c>MaxPlayers</c>. <paramref name="defaultValue"/> if it doesn't have it.
		/// </summary>
		public T GetMeta<T>( string key, T defaultValue = default )
		{
			meta ??= ReadMeta( Metadata ) ?? ImmutableDictionary<string, JsonElement>.Empty;
			if ( !meta.TryGetValue( key, out var value ) ) return defaultValue;

			try
			{
				return value.Deserialize<T>() ?? defaultValue;
			}
			catch ( Exception )
			{
				// Whatever its publisher wrote - not what was asked for
				return defaultValue;
			}
		}

		IReadOnlyDictionary<string, JsonElement> meta;

		/// <summary>
		/// The published meta out of an item's Steam metadata (<see cref="WorkshopItemMetaData.Meta"/>). Null if it has none.
		/// </summary>
		static IReadOnlyDictionary<string, JsonElement> ReadMeta( string metadata )
		{
			if ( string.IsNullOrWhiteSpace( metadata ) ) return null;

			try
			{
				var item = JsonSerializer.Deserialize<WorkshopItemMetaData>( metadata );
				if ( string.IsNullOrWhiteSpace( item.Meta ) ) return null;

				var meta = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>( item.Meta );
				return meta is null ? null : new Dictionary<string, JsonElement>( meta, StringComparer.OrdinalIgnoreCase );
			}
			catch ( JsonException )
			{
				return null;
			}
		}

		/// <summary>
		/// Copies mutable query fields so edits to a result cannot change the item cached by ID.
		/// </summary>
		internal QueryItem Copy()
		{
			var copy = (QueryItem)MemberwiseClone();
			copy.Tags = [.. Tags];
			copy.KeyValues = new( KeyValues, KeyValues.Comparer );
			return copy;
		}

		/// <summary>
		/// Install this item. This can return null if it's not of the right format.
		/// </summary>
		public async Task<Entry> Install( CancellationToken token = default )
		{
			var (folder, _) = await InstallAsync( Id, token: token );
			if ( folder is null ) return null;

			return CreateEntryFromFileSystem( new LocalFileSystem( folder, true ) );
		}

		/// <inheritdoc/>
		public override string ToString() => $"{Title} ({Id})";
	}

	/// <summary>
	/// What a preview on an item's page is - Steam's EItemPreviewType
	/// </summary>
	internal enum PreviewType
	{
		Image = 0,
		YouTubeVideo = 1,
		Sketchfab = 2,
		EnvironmentMapHorizontalCross = 3,
		EnvironmentMapLatLong = 4,
		Clip = 5,
	}

	/// <summary>
	/// One of the images or videos on an item's page
	/// </summary>
	internal sealed class ItemPreview
	{
		/// <summary>
		/// The image's url - or for a YouTube video, its id
		/// </summary>
		public string Url { get; init; }

		public PreviewType Type { get; init; }
	}
}
