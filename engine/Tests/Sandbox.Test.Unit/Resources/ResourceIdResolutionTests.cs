using System;

namespace ResourceTests;

/// <summary>
/// <see cref="ResourceId.ResolvePath"/> by host: the editor follows a GUID to the file that has it now; elsewhere a
/// reference's path is authoritative and only a GUID-only reference asks the GUID lookup. These swap the resource host's
/// lookups, so they run after the parallel batch.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ResourceIdResolutionTests
{
	static readonly Guid Known = Guid.NewGuid();
	const string Moved = "models/moved.vmdl";

	Func<bool> _resolvesByGuid;
	Func<Guid, string> _guidToPath;
	Func<Guid, string, string> _packagePath;
	int _lookups;

	[TestInitialize]
	public void SwapLookups()
	{
		_resolvesByGuid = ResourceServices.ResolvesByGuid;
		_guidToPath = ResourceServices.GuidToPath;
		_packagePath = ResourceServices.PackagePath;
		_lookups = 0;

		ResourceServices.GuidToPath = guid => { _lookups++; return guid == Known ? Moved : null; };
		ResourceServices.PackagePath = ( _, _ ) => { _lookups++; return null; };
	}

	[TestCleanup]
	public void RestoreLookups()
	{
		ResourceServices.ResolvesByGuid = _resolvesByGuid;
		ResourceServices.GuidToPath = _guidToPath;
		ResourceServices.PackagePath = _packagePath;
	}

	[TestMethod]
	public void RuntimePathWinsWithoutAskingTheGuidLookup()
	{
		ResourceServices.ResolvesByGuid = () => false;

		var stale = new ResourceId { Guid = Known, Path = "models/original.vmdl" };
		Assert.IsTrue( stale.IsPathAuthoritative );
		Assert.AreEqual( "models/original.vmdl", stale.ResolvePath() );
		Assert.IsNull( stale.ResolvePackagePath() );
		Assert.AreEqual( 0, _lookups, "A reference with a path never consults the GUID maps" );
	}

	[TestMethod]
	public void RuntimeGuidOnlyUsesOnlyWhatIsKnown()
	{
		ResourceServices.ResolvesByGuid = () => false;

		Assert.AreEqual( Moved, new ResourceId { Guid = Known }.ResolvePath() );
		Assert.IsNull( new ResourceId { Guid = Guid.NewGuid() }.ResolvePath() );
		Assert.IsFalse( new ResourceId { Guid = Known }.IsPathAuthoritative );
	}

	[TestMethod]
	public void EditorFollowsGuidToRenamedFile()
	{
		ResourceServices.ResolvesByGuid = () => true;

		var stale = new ResourceId { Guid = Known, Path = "models/original.vmdl" };
		Assert.IsFalse( stale.IsPathAuthoritative );
		Assert.AreEqual( Moved, stale.ResolvePath() );

		// An unknown GUID falls back to the stored path
		Assert.AreEqual( "models/original.vmdl", new ResourceId { Guid = Guid.NewGuid(), Path = "models/original.vmdl" }.ResolvePath() );
	}

	[TestMethod]
	public void PathOnlyReferencesResolveToTheirPathInEitherHost()
	{
		foreach ( var editor in new[] { false, true } )
		{
			ResourceServices.ResolvesByGuid = () => editor;
			Assert.AreEqual( "models/a.vmdl", new ResourceId { Path = "models/a.vmdl" }.ResolvePath() );
		}

		Assert.AreEqual( 0, _lookups );
	}
}
