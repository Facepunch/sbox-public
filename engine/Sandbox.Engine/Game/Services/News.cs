namespace Sandbox.Services;

/// <summary>
/// News Posts
/// </summary>
public sealed class News
{
	public Guid Id { get; private set; }
	public DateTimeOffset Created { get; private set; }
	public string Title { get; private set; }
	public string Summary { get; private set; }
	public string Url { get; private set; }
	public Sandbox.Services.Players.Profile Author { get; private set; }
	public string Media { get; private set; }

	/// <summary>
	/// Legacy package link. News posts are platform-wide now, so this is always null.
	/// </summary>
	[Obsolete( "News posts no longer belong to packages." )]
	public Package Package => null;

	/// <summary>
	/// Legacy package news. Always returns an empty array.
	/// </summary>
	[Obsolete( "Package news is no longer supported. Use GetPlatformNews." )]
	public static Task<News[]> GetPackageNews( string package, int take = 10, int skip = 0 ) => Task.FromResult( Array.Empty<News>() );

	/// <summary>
	/// Legacy organization news. Always returns an empty array.
	/// </summary>
	[Obsolete( "Organization news is no longer supported. Use GetPlatformNews." )]
	public static Task<News[]> GetOrganizationNews( string org, int take = 10, int skip = 0 ) => Task.FromResult( Array.Empty<News>() );

	/// <summary>
	/// Legacy news feed. Always returns an empty array.
	/// </summary>
	[Obsolete( "Use GetPlatformNews." )]
	public static Task<News[]> GetNews( int take = 10, int skip = 0 ) => Task.FromResult( Array.Empty<News>() );

	public static async Task<News[]> GetPlatformNews( int take = 10, int skip = 0 )
	{
		take = take.Clamp( 1, 20 );
		skip = skip.Clamp( 0, 1000 );

		try
		{
			var posts = await Sandbox.Backend.News.GetPlatformNews( take, skip );
			if ( posts is null ) return Array.Empty<News>();

			return posts.Select( From ).ToArray();
		}
		catch ( Exception )
		{
			return default;
		}
	}

	internal static News From( Sandbox.Services.NewsPostDto p )
	{
		if ( p is null ) return default;

		// TODO - NewsPostDto actually has all the sections and the content
		// so we could show these guys 100% in engine at some point.

		return new News
		{
			Id = p.Id,
			Created = p.Created,
			Title = p.Title,
			Summary = p.Summary,
			Url = p.Url,
			Author = Sandbox.Services.Players.Profile.From( p.Author ),
			Media = p.Media
		};
	}
}
