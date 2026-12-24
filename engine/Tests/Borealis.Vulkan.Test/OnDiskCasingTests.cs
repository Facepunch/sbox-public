using Borealis.Backend;
using Borealis.Content;
using Borealis.Slang;
using System.IO;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>
/// An offline compile's source as it's spelled on disk (<see cref="SlangCompiler.OnDiskCasing"/>), where the file system ignores
/// case: mixed-case folders and file names come back as they are on disk, each folder listed once while it's unchanged, and
/// again after a rename of case alone. A name there as given stays as given, and so does one that two siblings differ from in
/// case alone (a case-sensitive volume's). A folder that doesn't ignore case keeps every name as given. No device.
/// </summary>
[TestClass, DoNotParallelize]
public class OnDiskCasingTests
{
	string folder, shaders, lower;
	bool insensitive;
	Func<string, IReadOnlyList<string>, bool> ignoresCase;

	[TestInitialize]
	public void Begin()
	{
		folder = Path.Combine( Path.GetTempPath(), $"borealis-casing-{Guid.NewGuid():N}" );
		shaders = Path.Combine( folder, "MyGame", "Shaders" );
		lower = Path.Combine( folder, "mygame", "shaders" );
		Directory.CreateDirectory( shaders );
		insensitive = SlangCompiler.CaseInsensitiveFiles;
		ignoresCase = SlangCompiler.FolderIgnoresCase;

		// This test's folders stand for a case-insensitive volume's wherever it runs
		SlangCompiler.CaseInsensitiveFiles = true;
		SlangCompiler.FolderIgnoresCase = ( _, _ ) => true;
	}

	[TestCleanup]
	public void End()
	{
		SlangCompiler.CaseInsensitiveFiles = insensitive;
		SlangCompiler.FolderIgnoresCase = ignoresCase;
		Directory.Delete( folder, true );
	}

	[TestMethod]
	public async Task AssetAndProjectScansReuseTheSameArchive()
	{
		var core = ContentFiles.FindGame().Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		var library = Path.Combine( core, "shaders" );
		var compiler = new SlangCompiler( EngineFolders.NativeIn( Path.GetDirectoryName( core ) ), [library] ) { CacheFolder = Path.Combine( folder, "build" ), UseOffline = false };
		var source = Path.Combine( shaders, "Sky.shader" );
		var asset = Path.Combine( lower, "sky.shader" );
		File.WriteAllText( source, """
			#include "sbox/pass.slangh"
			Mode( Default );
			[shader("pixel")]
			float4 MainPs() : SV_Target0 { return 1; }
			""" );

		var log = new List<string>();
		Task<OfflineResult> Cook( string path ) => OfflineShaders.CompileArchive( compiler, path, null, library, log.Add );
		Assert.AreEqual( OfflineResult.Compiled, await Cook( source ), string.Join( "\n", log ) );
		Assert.AreEqual( OfflineResult.UpToDate, await Cook( asset ), "Asset lookup" );
		Assert.AreEqual( OfflineResult.UpToDate, await Cook( source ), "Project scan" );
	}

	[TestMethod]
	public void PathsAreSpelledAsOnDiskListingEachFolderOnce()
	{
		File.WriteAllText( Path.Combine( shaders, "Water_Surface.shader" ), "" );
		File.WriteAllText( Path.Combine( shaders, "Sky.shader" ), "" );

		SlangCompiler.CaseInsensitiveFiles = false;
		var listings = SlangCompiler.DiskNameListings;
		Assert.AreEqual( Path.Combine( lower, "sky.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( lower, "sky.shader" ) ), "as given where case matters" );
		Assert.AreEqual( listings, SlangCompiler.DiskNameListings, "nothing listed" );

		SlangCompiler.CaseInsensitiveFiles = true;
		Assert.AreEqual( Path.Combine( shaders, "Water_Surface.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( lower, "water_surface.shader" ) ) );
		var first = SlangCompiler.DiskNameListings - listings;
		Assert.IsTrue( first > 0, "folders listed" );

		// Another file in the same folders: listed already
		Assert.AreEqual( Path.Combine( shaders, "Sky.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( lower, "SKY.shader" ) ) );
		// Its own folders listed once; the temp folder and the root above them may have moved meanwhile (other processes)
		Assert.IsTrue( SlangCompiler.DiskNameListings - listings - first <= 2, "each folder listed once" );

		// A file made since is found; past what exists, as given
		File.WriteAllText( Path.Combine( shaders, "New_One.shader" ), "" );
		Assert.AreEqual( Path.Combine( shaders, "New_One.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( lower, "new_one.shader" ) ) );
		Assert.AreEqual( Path.Combine( shaders, "missing", "x.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( lower, "missing", "x.shader" ) ) );
	}

	/// <summary>A rename of case alone is seen: the folder's time moves, and it's listed again.</summary>
	[TestMethod]
	public void ARenameOfCaseAloneIsSeen()
	{
		var before = Path.Combine( shaders, "Water.shader" );
		File.WriteAllText( before, "" );
		Assert.AreEqual( before, SlangCompiler.OnDiskCasing( Path.Combine( lower, "water.shader" ) ) );

		var after = Path.Combine( shaders, "WATER_renamed.shader" );
		File.Move( before, after );
		Directory.SetLastWriteTimeUtc( shaders, DateTime.UtcNow.AddMinutes( 1 ) );
		Assert.AreEqual( after, SlangCompiler.OnDiskCasing( Path.Combine( lower, "water_renamed.shader" ) ) );

		var renamed = Path.Combine( shaders, "Water_Renamed.shader" );
		File.Move( after, renamed );
		Directory.SetLastWriteTimeUtc( shaders, DateTime.UtcNow.AddMinutes( 2 ) );
		Assert.AreEqual( renamed, SlangCompiler.OnDiskCasing( Path.Combine( lower, "water_renamed.shader" ) ), "the case it has now, not the one listed before" );
	}

	/// <summary>
	/// Siblings that differ in case alone (a case-sensitive volume's): each asked for by its own name is that one, and a
	/// spelling of neither stays as given rather than picking whichever was listed first.
	/// </summary>
	[TestMethod]
	public void SiblingsThatDifferInCaseAreEachTheirOwn()
	{
		File.WriteAllText( Path.Combine( shaders, "Sky.shader" ), "upper" );
		// Only a volume that keeps case apart holds both (Windows' NTFS folders don't, unless made case-sensitive)
		if ( File.Exists( Path.Combine( shaders, "sky.shader" ) ) ) Assert.Inconclusive( "The temp folder ignores case: siblings can't differ in case alone there" );
		File.WriteAllText( Path.Combine( shaders, "sky.shader" ), "lower" );
		Assert.AreEqual( Path.Combine( shaders, "Sky.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( shaders, "Sky.shader" ) ) );
		Assert.AreEqual( Path.Combine( shaders, "sky.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( shaders, "sky.shader" ) ) );
		Assert.AreEqual( Path.Combine( shaders, "SKY.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( shaders, "SKY.shader" ) ), "neither: as given" );
	}

	/// <summary>A folder found not to ignore case (this machine's, where it's case-sensitive) keeps every name as given.</summary>
	[TestMethod]
	public void AFolderThatKeepsCaseKeepsNamesAsGiven()
	{
		File.WriteAllText( Path.Combine( shaders, "Water.shader" ), "" );
		SlangCompiler.FolderIgnoresCase = ( _, _ ) => false;
		Assert.AreEqual( Path.Combine( shaders, "water.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( shaders, "water.shader" ) ) );

		// The probe itself, on this machine's temp folder
		if ( !OperatingSystem.IsLinux() ) return;
		SlangCompiler.FolderIgnoresCase = ignoresCase;
		var probe = Path.Combine( folder, "probe" );
		Directory.CreateDirectory( probe );
		File.WriteAllText( Path.Combine( probe, "Water.shader" ), "" );
		Assert.AreEqual( Path.Combine( probe, "water.shader" ), SlangCompiler.OnDiskCasing( Path.Combine( probe, "water.shader" ) ), "Linux's temp folder keeps case" );
	}
}
