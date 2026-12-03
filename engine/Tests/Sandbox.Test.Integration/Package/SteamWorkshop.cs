using System;
using System.IO;

namespace PackageTests;

/// <summary>
/// Packages hosted on the Workshop download through a logged-on Steam client. A run without one (a CI container, a Linux
/// box with no Steam) can't get them: tests that install one are inconclusive there, with why, rather than failing.
/// </summary>
internal static class SteamWorkshop
{
	public static bool Available => SteamNative.User.IsAvailable() && SteamNative.User.IsLoggedOn();

	/// <summary>Run <paramref name="install"/>; a Workshop item it couldn't get without Steam makes the test inconclusive.</summary>
	public static async Task<T> Install<T>( Func<Task<T>> install )
	{
		try
		{
			return await install();
		}
		catch ( IOException e ) when ( !Available && e.Message.StartsWith( "Couldn't install Workshop item", StringComparison.Ordinal ) )
		{
			throw new AssertInconclusiveException( $"Workshop items download through a logged-on Steam client, and this run has none ({e.Message})" );
		}
	}
}
