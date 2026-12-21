using System;
using Sandbox;
using Sandbox.Services;

namespace ServicesTests;

/// <summary>
/// Joining a server again reads what the backend said about each pinned revision, and each revision's
/// manifest, from disk instead of asking again.
/// </summary>
[TestClass]
[DoNotParallelize]
public class KnownRevisionCacheTest
{
	static MemoryFileSystem _fs;

	[ClassInitialize]
	public static void Init( TestContext _ )
	{
		_fs = new MemoryFileSystem();
		ServiceCache.FilesystemOverride = _fs;
	}

	[ClassCleanup]
	public static void Cleanup()
	{
		ServiceCache.FilesystemOverride = null;
	}

	static string WriteKnown( string ident, long revision )
	{
		var json = $$"""
		{
			"Org": { "Ident": "knownorg" },
			"Ident": "{{ident}}",
			"Title": "Known {{ident}}",
			"Interaction": {},
			"LoadingScreen": {},
			"Version": { "Id": {{revision}}, "ManifestUrl": "http://127.0.0.1:9/manifest/{{revision}}?v=0a0b0c0d&s=2" }
		}
		""";

		_fs.CreateDirectory( "/.source2/cache/services" );
		_fs.WriteAllText( $"/.source2/cache/services/package.knownorg.{ident}.json", json );
		return $"knownorg.{ident}";
	}

	[TestMethod]
	public void TheSameRevisionComesFromDisk()
	{
		var ident = WriteKnown( "same", 1234 );

		var package = Package.FetchKnownRevision( ident, 1234 );

		Assert.IsNotNull( package );
		Assert.AreEqual( "Known same", package.Title );
		Assert.AreEqual( 1234, package.Revision.VersionId );
		Assert.IsTrue( ((RemotePackage)package).KnownFromDisk );
	}

	[TestMethod]
	public void AnotherRevisionAsksTheBackend()
	{
		var ident = WriteKnown( "other", 1234 );

		Assert.IsNull( Package.FetchKnownRevision( ident, 1235 ) );
		Assert.IsNull( Package.FetchKnownRevision( "knownorg.never_installed", 1234 ) );
	}

	[TestMethod]
	public void AnOldAnswerAsksTheBackend()
	{
		var ident = WriteKnown( "old", 77 );
		var age = Package.KnownRevisionAge;
		try
		{
			Package.KnownRevisionAge = TimeSpan.FromMilliseconds( -1 );
			Assert.IsNull( Package.FetchKnownRevision( ident, 77 ) );
		}
		finally
		{
			Package.KnownRevisionAge = age;
		}

		Assert.IsNotNull( Package.FetchKnownRevision( ident, 77 ) );
	}

	[TestMethod]
	public void ReadBackIsNotWrittenAgain()
	{
		var ident = WriteKnown( "kept", 5 );
		var path = "/.source2/cache/services/package.knownorg.kept.json";
		var before = _fs.ReadAllText( path );

		var package = Package.FetchKnownRevision( ident, 5 );
		package.RememberForOffline();

		Assert.AreEqual( before, _fs.ReadAllText( path ), "a package read back from disk keeps the file it came from, so its age stays honest" );
	}

	[TestMethod]
	public async Task TheSameManifestComesFromDisk()
	{
		var revision = new PackageRevision { AssetVersionId = 9001, ManifestUrl = "http://127.0.0.1:9/manifest/9001?v=0a0b0c0d&s=2" };
		ServiceCache.WriteDisk( "manifest.9001.v=0a0b0c0d&s=2", new ManifestSchema
		{
			Schema = 2,
			Files = [new ManifestSchema.File { Path = "models/known.vmdl_c", Crc = "1", Size = 3 }]
		} );

		// Nothing listens there: the manifest can only come from disk
		await revision.DownloadManifestAsync( default );

		var manifest = ((Package.IRevision)revision).Manifest;
		Assert.IsNotNull( manifest );
		Assert.AreEqual( "models/known.vmdl_c", manifest.Files[0].Path );
	}

	[TestMethod]
	public async Task AChangedManifestIsNotTakenFromDisk()
	{
		// Same revision, but the URL's hash says it's another manifest than the one on disk
		var revision = new PackageRevision { AssetVersionId = 9002, ManifestUrl = "http://127.0.0.1:9/manifest/9002?v=ffffffff&s=2" };
		ServiceCache.WriteDisk( "manifest.9002.v=0a0b0c0d&s=2", new ManifestSchema { Schema = 2, Files = [new ManifestSchema.File { Path = "stale" }] } );

		await revision.DownloadManifestAsync( default );

		Assert.IsNull( ((Package.IRevision)revision).Manifest );
	}
}
