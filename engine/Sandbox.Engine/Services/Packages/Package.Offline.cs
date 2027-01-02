using Sandbox.Services;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Getting at installed packages when we can't reach the backend
/// </summary>
public partial class Package
{
	/// <summary>
	/// Package information without the backend - what the backend told us when we last installed it, or
	/// subscribed to its workshop item. Null if we've got nothing.
	/// </summary>
	static Package FetchOffline( string packageIdent )
	{
		if ( !ServiceCache.TryReadDisk<PackageDto>( OfflineCacheKey( packageIdent ), out var dto ) )
			return null;

		Log.Info( $"Couldn't reach the backend, using what we knew about {packageIdent} when we installed it" );

		var package = new RemotePackage();
		package.UpdateFromDto( dto );
		return package;
	}

	/// <summary>
	/// How long what the backend said about a revision is used again without asking. A revision's files don't
	/// change, so this only bounds how stale the rest gets (title, thumbnails, whether it's still public).
	/// </summary>
	internal static TimeSpan KnownRevisionAge { get; set; } = TimeSpan.FromDays( 7 );

	/// <summary>
	/// What the backend told us about this exact revision when we last installed it, if that wasn't
	/// longer ago than <see cref="KnownRevisionAge"/>. A server names its packages by revision, so
	/// joining one again needn't ask the backend about each of them. Null otherwise.
	/// </summary>
	internal static Package FetchKnownRevision( string packageIdent, long revision )
	{
		if ( revision <= 0 ) return null;
		if ( !ServiceCache.TryReadDisk<PackageDto>( OfflineCacheKey( packageIdent ), out var dto, out var age ) )
			return null;

		if ( dto.Version?.Id != revision || age.Duration() > KnownRevisionAge )
			return null;

		var package = new RemotePackage { KnownFromDisk = true };
		package.UpdateFromDto( dto );
		return package;
	}

	static readonly ProfileScope CpuRememberForOffline = new( "Package.RememberForOffline" );

	/// <summary>
	/// Keep what the backend told us about this package, so it can be installed again offline. One read back
	/// from disk is left as it is, so its age stays the time the backend said it.
	/// </summary>
	internal void RememberForOffline()
	{
		using var cpu = CpuRememberForOffline.Start();
		if ( this is RemotePackage { Dto: { } dto, KnownFromDisk: false } )
			ServiceCache.WriteDisk( OfflineCacheKey( FullIdent ), dto );
	}

	internal Task RememberForOfflineAsync()
	{
		using var cpu = CpuRememberForOffline.Start();
		if ( this is not RemotePackage { Dto: { } dto, KnownFromDisk: false } )
			return Task.CompletedTask;

		return ServiceCache.WriteDiskAsync( OfflineCacheKey( FullIdent ), dto );
	}

	static string OfflineCacheKey( string packageIdent ) => $"package.{packageIdent}";

	static string StripVersion( string packageIdent )
	{
		var hash = packageIdent.IndexOf( '#' );
		return hash < 0 ? packageIdent : packageIdent[..hash];
	}
}
