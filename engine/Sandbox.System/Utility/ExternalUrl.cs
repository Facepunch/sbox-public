using System;

namespace Sandbox;

/// <summary>Validates external web links before passing them to the operating system.</summary>
internal static class ExternalUrl
{
	internal static bool TryNormalize( string url, out string safeUrl )
	{
		safeUrl = null;

		if ( string.IsNullOrWhiteSpace( url ) || url.Length > 2048 )
			return false;

		if ( !Uri.TryCreate( url, UriKind.Absolute, out var uri ) )
			return false;

		if ( uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps )
			return false;

		if ( !string.IsNullOrEmpty( uri.UserInfo ) || string.IsNullOrEmpty( uri.Host ) )
			return false;

		// A host can parse but still not be valid IDN (e.g. a lone zero width joiner), which throws here
		try
		{
			safeUrl = new UriBuilder( uri ) { Host = uri.IdnHost }.Uri.AbsoluteUri;
			return true;
		}
		catch ( UriFormatException )
		{
			return false;
		}
	}
}
