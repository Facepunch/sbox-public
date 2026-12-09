using System;
using Borealis.Source2.Shaders;

namespace BorealisTests;

/// <summary>
/// The shaders Borealis.Vulkan's renderer keeps by the path materials name them with (<see cref="ShadersByPath"/>), as a
/// material resolves its shader before and after its file is dropped into a folder: a path not found is forgotten once a
/// shader file is written or a mount changes, and a material that kept the miss resolves again; one found in a root is kept,
/// one found where a mount may change it is looked for again.
/// </summary>
[TestClass]
public class ShadersByPathTests
{
	/// <summary>A material's shader as BorealisVulkanRenderBackend.ShaderOf resolves it: by version, then by path, then loaded.</summary>
	sealed class Material
	{
		public ShaderFile Shader;
		public int Loaded = -1;
		public int Loads;

		public ShaderFile Resolve( ShadersByPath shaders, long generation, string path, Func<ShaderFile> load, long mounts = 0, bool mountDependent = false )
		{
			shaders.Observe( (0, mounts), generation );
			if ( Loaded == shaders.Version ) return Shader;
			if ( !shaders.TryGet( path, out var shader ) )
			{
				Loads++;
				shader = load();
				shaders.Set( path, shader, mountDependent );
			}

			(Shader, Loaded) = (shader, shaders.Version);
			return shader;
		}
	}

	[TestMethod]
	public void AMaterialsMissIsResolvedAgainOnceAShaderFileIsWritten()
	{
		// Any shader will do: what is cached by path is the object, so it needs no compiled file
		var unlit = ShaderFile.FromModule( "shaders/dropped.shader", [], [], [] );
		var shaders = new ShadersByPath();
		var material = new Material();
		var other = new Material();
		ShaderFile onDisk = null;

		Assert.IsNull( material.Resolve( shaders, 0, "shaders/dropped.shader", () => onDisk ) );
		Assert.IsNull( material.Resolve( shaders, 0, "shaders/dropped.shader", () => onDisk ) );
		Assert.IsNull( other.Resolve( shaders, 0, "shaders/dropped.shader", () => onDisk ) );
		Assert.AreEqual( 1, material.Loads + other.Loads, "the miss is kept while nothing is written" );

		// The shader is dropped into a mounted folder and its file told written
		onDisk = unlit;
		Assert.AreSame( unlit, material.Resolve( shaders, 1, "shaders/dropped.shader", () => onDisk ), "the same material resolves again" );
		Assert.AreSame( unlit, other.Resolve( shaders, 1, "shaders/dropped.shader", () => onDisk ), "another of the path finds it kept" );
		Assert.AreEqual( 2, material.Loads + other.Loads );

		// Found shaders are asked for again after a later write (the library hands back the same one while its file is
		// unchanged), and kept while nothing is written
		Assert.AreSame( unlit, material.Resolve( shaders, 2, "shaders/dropped.shader", () => onDisk ) );
		Assert.AreEqual( 3, material.Loads + other.Loads );
		var version = shaders.Version;
		Assert.AreSame( unlit, material.Resolve( shaders, 2, "shaders/dropped.shader", () => null ) );
		Assert.AreEqual( version, shaders.Version, "nothing written: nothing forgotten" );
	}

	/// <summary>
	/// A shader found in a root under its own name is asked for again once a shader file is written, so a rewrite of it (a
	/// .shader whose new version adds a mode) reaches the materials that resolved it; the shader it had is told when the path
	/// finds another, so the materials holding it take the new one, and not when it finds the same.
	/// </summary>
	[TestMethod]
	public void ARootHitIsAskedForAgainOnceAShaderFileIsWritten()
	{
		var before = ShaderFile.FromModule( "shaders/rewritten.shader", [], [], [] );
		var after = ShaderFile.FromModule( "shaders/rewritten.shader", [], [], [] );
		var shaders = new ShadersByPath();
		var material = new Material();
		var onDisk = before;
		Assert.AreSame( before, material.Resolve( shaders, 0, "shaders/rewritten.shader", () => onDisk ) );

		// Written, unchanged: the same shader, nothing to replace
		shaders.Observe( (0, 0), 1 );
		Assert.IsFalse( shaders.TryGet( "shaders/rewritten.shader", out _ ), "asked for again" );
		Assert.IsNull( shaders.Set( "shaders/rewritten.shader", before, false ) );

		// Rewritten: another shader, and the one it had is told
		onDisk = after;
		shaders.Observe( (0, 0), 2 );
		Assert.IsFalse( shaders.TryGet( "shaders/rewritten.shader", out _ ) );
		Assert.AreSame( before, shaders.Set( "shaders/rewritten.shader", after, false ), "the materials of the old one take the new" );
		Assert.AreSame( after, material.Resolve( shaders, 2, "shaders/rewritten.shader", () => onDisk ) );
	}

	/// <summary>
	/// A miss of a mount that couldn't be read (a source folder that failed to lay out) is forgotten a moment later, with
	/// nothing mounted or written: the next look finds what the mount has.
	/// </summary>
	[TestMethod]
	public void AMissOfAnUnreadableMountIsAskedForAgainSoon()
	{
		var mounted = ShaderFile.FromModule( "shaders/unreadable.shader", [], [], [] );
		var shaders = new ShadersByPath();
		shaders.Observe( (0, 0), 0 );
		shaders.Set( "shaders/unreadable.shader", null, true, retry: true );
		shaders.Set( "shaders/kept_miss.shader", null, true );
		shaders.Observe( (0, 0), 0 );
		Assert.IsTrue( shaders.TryGet( "shaders/unreadable.shader", out _ ), "kept a moment" );
		System.Threading.Thread.Sleep( 1100 );
		shaders.Observe( (0, 0), 0 );
		Assert.IsFalse( shaders.TryGet( "shaders/unreadable.shader", out _ ), "then asked for again" );
		Assert.IsNull( shaders.Set( "shaders/unreadable.shader", mounted, true ) );
		Assert.IsTrue( shaders.TryGet( "shaders/unreadable.shader", out var found ) );
		Assert.AreSame( mounted, found );
	}

	/// <summary>
	/// A path not found is looked for again once a package mounts, with no shader file written: the package may have it.
	/// </summary>
	[TestMethod]
	public void AMaterialsMissIsResolvedAgainOnceAPackageMounts()
	{
		var packaged = ShaderFile.FromModule( "shaders/packaged.shader", [], [], [] );
		var shaders = new ShadersByPath();
		var material = new Material();
		ShaderFile available = null;

		Assert.IsNull( material.Resolve( shaders, 0, "shaders/packaged.shader", () => available, mounts: 1 ) );
		Assert.IsNull( material.Resolve( shaders, 0, "shaders/packaged.shader", () => available, mounts: 1 ) );
		Assert.AreEqual( 1, material.Loads, "the miss is kept while nothing mounts" );

		// The package mounts: the files' version moves, nothing is written
		available = packaged;
		Assert.AreSame( packaged, material.Resolve( shaders, 0, "shaders/packaged.shader", () => available, mounts: 2, mountDependent: true ), "the same material resolves again" );
		Assert.AreEqual( 2, material.Loads );
	}

	/// <summary>
	/// A shader found in a mount (or where one may shadow it) is looked for again once the mounts change or a shader file is
	/// written, so a package mounted later, or one unmounted, changes what its materials draw; one found in a root is kept.
	/// </summary>
	[TestMethod]
	public void AMountedHitIsResolvedAgainWhenTheMountsChange()
	{
		var mounted = ShaderFile.FromModule( "shaders/mounted.shader", [], [], [] );
		var replaced = ShaderFile.FromModule( "shaders/mounted.shader", [], [], [] );
		var engine = ShaderFile.FromModule( "shaders/engine.shader", [], [], [] );
		var shaders = new ShadersByPath();
		var material = new Material();
		var root = new Material();
		var onDisk = mounted;

		Assert.AreSame( mounted, material.Resolve( shaders, 0, "shaders/mounted.shader", () => onDisk, mounts: 1, mountDependent: true ) );
		Assert.AreSame( engine, root.Resolve( shaders, 0, "shaders/engine.shader", () => engine, mounts: 1 ) );
		Assert.AreSame( mounted, material.Resolve( shaders, 0, "shaders/mounted.shader", () => onDisk, mounts: 1, mountDependent: true ) );
		Assert.AreEqual( 1, material.Loads, "kept while the mounts stay" );

		// Another package mounts over it: the mounted hit is looked for again, the root's isn't
		onDisk = replaced;
		Assert.AreSame( replaced, material.Resolve( shaders, 0, "shaders/mounted.shader", () => onDisk, mounts: 2, mountDependent: true ) );
		Assert.AreSame( engine, root.Resolve( shaders, 0, "shaders/engine.shader", () => null, mounts: 2 ) );
		Assert.AreEqual( 2, material.Loads );
		Assert.AreEqual( 1, root.Loads, "a root's shader isn't shadowed by a mount" );

		// A shader file written in the mount: looked for again too
		Assert.AreSame( replaced, material.Resolve( shaders, 1, "shaders/mounted.shader", () => onDisk, mounts: 2, mountDependent: true ) );
		Assert.AreEqual( 3, material.Loads );
		Assert.AreEqual( 1, root.Loads );
	}

	/// <summary>
	/// A path that finds another shader keeps drawing the one it had until the frame's handoff: then it's handed over once,
	/// and once published the path draws the new one (what resolved to the old one resolves again).
	/// </summary>
	[TestMethod]
	public void AReplacedShaderIsPublishedAtTheHandoff()
	{
		var before = ShaderFile.FromModule( "shaders/handed.shader", [], [], [] );
		var after = ShaderFile.FromModule( "shaders/handed.shader", [], [], [] );
		var shaders = new ShadersByPath();
		shaders.Observe( (0, 0), 0 );
		shaders.Set( "shaders/handed.shader", before, true );
		shaders.Observe( (0, 1), 0 );
		Assert.AreSame( before, shaders.Set( "shaders/handed.shader", after, true ) );
		shaders.Defer( "shaders/handed.shader", before, after, true );

		// Draws recording meanwhile still get the one their materials hold
		Assert.IsTrue( shaders.TryGet( "shaders/handed.shader", out var during ) );
		Assert.AreSame( before, during );
		Assert.IsTrue( shaders.AnyDeferred );

		var version = shaders.Version;
		var taken = shaders.TakeDeferred();
		Assert.AreEqual( 1, taken.Length );
		Assert.AreSame( after, taken[0].Now );
		Assert.IsFalse( shaders.AnyDeferred, "handed over once" );
		shaders.Publish( taken[0] );
		Assert.IsTrue( shaders.TryGet( "shaders/handed.shader", out var published ) );
		Assert.AreSame( after, published );
		Assert.AreNotEqual( version, shaders.Version );
	}

	/// <summary>
	/// A shader compiled while running forgets what's kept, but not what other paths had: one of them found again as another
	/// still says which it had (its materials move), the compiled one's doesn't (its materials took it already).
	/// </summary>
	[TestMethod]
	public void CompilingOneShaderKeepsTheOthersHistory()
	{
		var a = ShaderFile.FromModule( "shaders/a.shader", [], [], [] );
		var rewrittenA = ShaderFile.FromModule( "shaders/a.shader", [], [], [] );
		var b = ShaderFile.FromModule( "shaders/b.shader", [], [], [] );
		var compiledB = ShaderFile.FromModule( "shaders/b.shader", [], [], [] );
		var shaders = new ShadersByPath();
		shaders.Observe( (0, 0), 0 );
		shaders.Set( "shaders/a.shader", a, false );
		shaders.Set( "shaders/b.shader", b, false );

		shaders.Clear( path => path.Equals( "shaders/b.shader", StringComparison.OrdinalIgnoreCase ) );
		Assert.IsFalse( shaders.TryGet( "shaders/a.shader", out _ ) );
		Assert.IsNull( shaders.Set( "shaders/b.shader", compiledB, false ), "the compiled one's materials took it already" );
		Assert.AreSame( a, shaders.Set( "shaders/a.shader", rewrittenA, false ), "A's materials still move from the one they hold" );
	}

	/// <summary>
	/// A lower place's shader found because a mount couldn't be read (a fallback in the preferred one's stead) is asked for
	/// again a moment later, and the one it had is told when the mount's is found.
	/// </summary>
	[TestMethod]
	public void AFallbackFoundForAnUnreadableMountIsAskedForAgainSoon()
	{
		var fallback = ShaderFile.FromModule( "shaders/preferred.shader", [], [], [] );
		var mounted = ShaderFile.FromModule( "shaders/preferred.shader", [], [], [] );
		var shaders = new ShadersByPath();
		shaders.Observe( (0, 0), 0 );
		shaders.Set( "shaders/preferred.shader", fallback, true, retry: true );
		shaders.Observe( (0, 0), 0 );
		Assert.IsTrue( shaders.TryGet( "shaders/preferred.shader", out _ ), "kept a moment" );
		System.Threading.Thread.Sleep( 1100 );
		shaders.Observe( (0, 0), 0 );
		Assert.IsFalse( shaders.TryGet( "shaders/preferred.shader", out _ ), "then asked for again" );
		Assert.AreSame( fallback, shaders.Set( "shaders/preferred.shader", mounted, true ), "its materials move to the mount's" );
	}
}
