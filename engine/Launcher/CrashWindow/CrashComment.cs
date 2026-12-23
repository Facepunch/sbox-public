using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace Sandbox;

/// <summary>What the user wrote about a crash, sent to Sentry as feedback on the crash's own report.</summary>
static class CrashComment
{
	public const int MaxLength = 4096;

	public static async Task SendAsync( string dsn, string eventId, string text )
	{
		try
		{
			using var client = new HttpClient { Timeout = TimeSpan.FromSeconds( 8 ) };
			using var content = new ByteArrayContent( Envelope( dsn, eventId, text, DateTimeOffset.UtcNow ) );
			using var response = await client.PostAsync( EnvelopeUrl( dsn ), content ).ConfigureAwait( false );
			response.EnsureSuccessStatusCode();
		}
		catch ( Exception e ) when ( e is HttpRequestException or TaskCanceledException or UriFormatException )
		{
			Log.Warning( $"Couldn't send the comment: {e.Message}" );
		}
	}

	/// <summary>scheme://key@host/project to scheme://host/api/project/envelope/</summary>
	internal static Uri EnvelopeUrl( string dsn )
	{
		var uri = new Uri( dsn );
		return new UriBuilder( uri.Scheme, uri.Host, uri.Port, $"/api/{uri.LocalPath.Trim( '/' )}/envelope/" ).Uri;
	}

	/// <summary>https://develop.sentry.dev/sdk/data-model/envelope-items/#user-feedback</summary>
	internal static byte[] Envelope( string dsn, string eventId, string text, DateTimeOffset time )
	{
		if ( text.Length > MaxLength ) text = text[..MaxLength];

		var id = Guid.NewGuid().ToString( "N" );
		var payload = Encoding.UTF8.GetBytes( new JsonObject
		{
			["event_id"] = id,
			["timestamp"] = time.ToString( "O" ),
			["platform"] = "native",
			["level"] = "info",
			["contexts"] = new JsonObject
			{
				["feedback"] = new JsonObject
				{
					["message"] = text,
					["associated_event_id"] = eventId.Replace( "-", "" )
				}
			}
		}.ToJsonString() );

		using var stream = new MemoryStream();
		void Line( ReadOnlySpan<byte> bytes ) { stream.Write( bytes ); stream.WriteByte( (byte)'\n' ); }
		Line( Encoding.UTF8.GetBytes( new JsonObject { ["event_id"] = id, ["dsn"] = dsn }.ToJsonString() ) );
		Line( Encoding.UTF8.GetBytes( new JsonObject { ["type"] = "feedback", ["length"] = payload.Length }.ToJsonString() ) );
		Line( payload );
		return stream.ToArray();
	}
}
