using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Sandbox.Services;

/// <summary>Public catalogue reads for desktop apps, without sessions, publishing or game services.</summary>
public sealed class PublicCatalogClient : IDisposable
{
	readonly HttpClient client;
	public const string WebsiteTitle = "sbox.game";
	public const string WebsiteUrl = "https://sbox.game";

	public PublicCatalogClient( HttpMessageHandler handler = null, string url = "https://public.facepunch.com/sbox/" )
	{
		client = handler is null ? new HttpClient() : new HttpClient( handler );
		client.BaseAddress = new Uri( url.TrimEnd( '/' ) + "/" );
		client.Timeout = TimeSpan.FromSeconds( 30 );
	}

	public Task<PublicPackageSummary> GetPackageAsync( string ident, CancellationToken cancellationToken = default )
		=> client.GetFromJsonAsync( $"package/get/2/{Uri.EscapeDataString( ident )}", PublicCatalogJson.Default.PublicPackageSummary, cancellationToken );

	public Task<PublicNewsSummary[]> GetNewsAsync( int take, int skip = 0, CancellationToken cancellationToken = default )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( take );
		ArgumentOutOfRangeException.ThrowIfNegative( skip );
		return client.GetFromJsonAsync( $"news/platform?take={take}&skip={skip}", PublicCatalogJson.Default.PublicNewsSummaryArray, cancellationToken );
	}

	public void Dispose() => client.Dispose();
}

/// <summary>Only the published package fields a project browser displays.</summary>
public sealed class PublicPackageSummary
{
	public OrganizationMinimal Org { get; set; }
	public string Ident { get; set; }
	public string Title { get; set; }
	public string Thumb { get; set; }
	public int VotesUp { get; set; }
	public int VotesDown { get; set; }
	public long UsersNow { get; set; }
	public PublicPackageUsage UsageStats { get; set; }
	[JsonIgnore]
	public string Url => string.IsNullOrEmpty( Org.Ident ) || string.IsNullOrEmpty( Ident ) ? null
		: $"{PublicCatalogClient.WebsiteUrl}/{Uri.EscapeDataString( Org.Ident )}/{Uri.EscapeDataString( Ident )}";
}

public sealed class PublicPackageUsage
{
	public Group Total { get; set; }
	public struct Group { public long Users { get; set; } }
}

/// <summary>A platform news card, without article sections or player profiles.</summary>
public sealed class PublicNewsSummary
{
	public DateTimeOffset Created { get; set; }
	public string Title { get; set; }
	public string Url { get; set; }
	public string Media { get; set; }
	public string Image { get; set; }
	public string ImageThumb { get; set; }
}

[JsonSourceGenerationOptions( PropertyNameCaseInsensitive = true )]
[JsonSerializable( typeof( PublicPackageSummary ) )]
[JsonSerializable( typeof( PublicNewsSummary[] ) )]
internal partial class PublicCatalogJson : JsonSerializerContext { }
