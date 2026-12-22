using System.Runtime.Loader;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

/// <summary>
/// Fast hotload runs the incoming assembly's code as the outgoing one's, so <see cref="PackageLoader"/> only fast hotloads
/// between assemblies the runtime treats alike: both in sandboxed contexts, or neither. A local project whose access check is
/// turned on or off between two compiles reloads in full instead.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MixedTrustHotloadTest
{
	static async Task<(byte[] V1, byte[] V2)> CompileTwice()
	{
		var fileSystem = new MemoryFileSystem();
		fileSystem.WriteAllText( "/Probe.cs", "public static class Probe { public static int Get() => 1; }" );

		using var group = new CompileGroup( "MixedTrustHotload" ) { AllowFastHotload = true };
		var compiler = group.GetOrCreateCompiler( "mixedtrust.hotload" );
		compiler.AddSourceLocation( fileSystem );
		compiler.MarkForRecompile();
		await group.BuildAsync();
		Assert.IsTrue( compiler.Output.Successful, group.BuildResult.BuildDiagnosticsString() );
		var v1 = compiler.Output.AssemblyData;

		fileSystem.WriteAllText( "/Probe.cs", "public static class Probe { public static int Get() => 2; }" );
		compiler.MarkForRecompile();
		await group.BuildAsync();
		Assert.IsTrue( compiler.Output.Successful, group.BuildResult.BuildDiagnosticsString() );
		return (v1, compiler.Output.AssemblyData);
	}

	[TestMethod]
	[DataRow( true, true, true, DisplayName = "Both checked" )]
	[DataRow( false, false, true, DisplayName = "Both unchecked" )]
	[DataRow( true, false, false, DisplayName = "Checked, then unchecked" )]
	[DataRow( false, true, false, DisplayName = "Unchecked, then checked" )]
	public async Task FastHotload_OnlyBetweenAssembliesOfTheSameTrust( bool outgoingSandboxed, bool incomingSandboxed, bool fast )
	{
		var (v1, v2) = await CompileTwice();

		var fastHotload = HotloadManager.hotload_fast;
		var ignoreDebugger = ILHotload.IgnoreAttachedDebugger;
		HotloadManager.hotload_fast = true;
		ILHotload.IgnoreAttachedDebugger = true;
		var context = new LoadContext();
		try
		{
			using var loader = new PackageLoader( "MixedTrust", typeof( MixedTrustHotloadTest ).Assembly );

			// As PackageLoader.AddAssembly loads them, with the trust it decided for each
			var outgoing = context.LoadWithEmbeds( v1, false, outgoingSandboxed );
			var incoming = context.LoadWithEmbeds( v2, false, incomingSandboxed );
			Assert.AreEqual( outgoingSandboxed, SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( outgoing ) ), "control: the outgoing context" );
			Assert.AreEqual( incomingSandboxed, SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( incoming ) ), "control: the incoming context" );

			var name = outgoing.GetName();
			var first = loader.AddAssembly( new LoadedAssembly { Name = name.Name, Version = name.Version, Assembly = outgoing } );
			var second = loader.AddAssembly( new LoadedAssembly { Name = name.Name, Version = incoming.GetName().Version, Assembly = incoming } );

			if ( fast )
			{
				Assert.AreSame( first, second, "control: the same trust didn't fast hotload" );
				Assert.IsTrue( second.FastHotload );
			}
			else
			{
				Assert.AreSame( incoming, second.Assembly, "A change of trust was fast hotloaded" );
				Assert.IsTrue( second.FullHotload );
			}
		}
		finally
		{
			HotloadManager.hotload_fast = fastHotload;
			ILHotload.IgnoreAttachedDebugger = ignoreDebugger;
			context.UnloadChildren();
			context.Unload();
		}
	}
}
