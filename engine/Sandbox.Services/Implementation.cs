using Refit;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using static Sandbox.Services.ServiceApi;

namespace Sandbox;

public static class Backend
{
	public static IPackageApi Package { get; private set; }
	public static IVersionApi Version { get; private set; }
	public static IStatsApi Stats { get; private set; }
	public static ILeaderboardApi Leaderboards { get; private set; }
	public static IAccountApi Account { get; private set; }
	public static IBenchmarkApi Benchmarks { get; private set; }
	public static IAchievementApi Achievements { get; private set; }
	public static IPlayerApi Players { get; private set; }
	public static INewsApi News { get; private set; }
	public static INotificationApi Notifications { get; private set; }
	public static IStorageApi Storage { get; private set; }
	public static IUtilityApi Utility { get; private set; }
	public static IJamApi Jam { get; private set; }
	public static ICodeApi Code { get; private set; }
	public static IForumApi Forum { get; private set; }
	public static IPlatformApi Platform { get; private set; }
	public static IWorkshopApi Workshop { get; private set; }

	/// <summary>
	/// AI queries and cached conversations using the current game session.
	/// </summary>
	public static IAiApi Ai { get; private set; }

	private static HttpClient httpClient = null;

	//public static void Initialize( DelegatingHandler httpHandler, string url = "http://localhost:7071" )
	public static void Initialize( DelegatingHandler httpHandler, string url = "https://public.facepunch.com/sbox" )
	{
		var refitSettings = BuildSettings( url );

		httpClient = new HttpClient( httpHandler )
		{
			BaseAddress = new Uri( url ),
			Timeout = TimeSpan.FromMinutes( 15 )
		};

		Package = RestService.For<IPackageApi>( httpClient, refitSettings );
		Version = RestService.For<IVersionApi>( httpClient, refitSettings );
		Stats = RestService.For<IStatsApi>( httpClient, refitSettings );
		Leaderboards = RestService.For<ILeaderboardApi>( httpClient, refitSettings );
		Account = RestService.For<IAccountApi>( httpClient, refitSettings );
		Benchmarks = RestService.For<IBenchmarkApi>( httpClient, refitSettings );
		Achievements = RestService.For<IAchievementApi>( httpClient, refitSettings );
		Players = RestService.For<IPlayerApi>( httpClient, refitSettings );
		News = RestService.For<INewsApi>( httpClient, refitSettings );
		Notifications = RestService.For<INotificationApi>( httpClient, refitSettings );
		Storage = RestService.For<IStorageApi>( httpClient, refitSettings );
		Utility = RestService.For<IUtilityApi>( httpClient, refitSettings );
		Jam = RestService.For<IJamApi>( httpClient, refitSettings );
		Code = RestService.For<ICodeApi>( httpClient, refitSettings );
		Forum = RestService.For<IForumApi>( httpClient, refitSettings );
		Platform = RestService.For<IPlatformApi>( httpClient, refitSettings );
		Workshop = RestService.For<IWorkshopApi>( httpClient, refitSettings );
		Ai = RestService.For<IAiApi>( httpClient, refitSettings );
	}

	static RefitSettings BuildSettings( string url )
	{
		return new RefitSettings
		{
			UrlParameterFormatter = new Sandbox.Services.ParameterFormatter(),
			ContentSerializer = new CustomJsonContentSerializer(),
			Buffered = true
		};
	}

}

class CustomJsonContentSerializer : IHttpContentSerializer
{
	static readonly System.Text.Json.JsonSerializerOptions ReadOptions = new( Sandbox.Services.ServiceJsonContext.WithFallback ) { PropertyNameCaseInsensitive = true };

	public async Task<T> FromHttpContentAsync<T>( HttpContent content, CancellationToken cancellationToken = default )
	{
		// Read as bytes, decoding to a string goes through the process-wide encoding providers
		ReadOnlySpan<byte> json = await content.ReadAsByteArrayAsync();

		if ( json.StartsWith( Encoding.UTF8.Preamble ) ) json = json[Encoding.UTF8.Preamble.Length..];
		if ( json.Trim( " \t\r\n"u8 ).IsEmpty ) return default;

		return System.Text.Json.JsonSerializer.Deserialize<T>( json, ReadOptions );
	}

	public string GetFieldNameForProperty( PropertyInfo propertyInfo )
	{
		if ( propertyInfo is null )
			throw new ArgumentNullException( nameof( propertyInfo ) );

		return propertyInfo.GetCustomAttributes<JsonPropertyNameAttribute>( true )
				   .Select( a => a.Name )
				   .FirstOrDefault();
	}

	public HttpContent ToHttpContent<T>( T values )
	{
		var content = new ByteArrayContent( System.Text.Json.JsonSerializer.SerializeToUtf8Bytes( values ) );
		content.Headers.ContentType = new MediaTypeHeaderValue( "application/json" );
		return content;

	}
}
