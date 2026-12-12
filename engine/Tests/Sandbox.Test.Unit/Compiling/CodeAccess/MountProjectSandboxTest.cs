using System.Buffers;
using System.Runtime.Loader;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// Outside the editor the mount projects in mounts/ are compiled and loaded by Mounting.Directory, not the package
// loader. Their code goes through the access check, so like the editor it has to load into a sandboxed context.
[TestClass]
[DoNotParallelize]
public class MountProjectSandboxTest
{
	const string Source = """
		public static class MountProbe
		{
			public static object Pool() => System.Buffers.ArrayPool<byte>.Shared;
		}
		""";

	static async Task<(CompileGroup group, Compiler compiler, byte[] assembly)> Compile( string name, bool accessCheck )
	{
		var fileSystem = new MemoryFileSystem();
		fileSystem.WriteAllText( "/MountProbe.cs", Source );

		var group = new CompileGroup( name );
		var compiler = group.GetOrCreateCompiler( name );
		compiler.SetConfiguration( compiler.GetConfiguration() with { Whitelist = accessCheck } );
		compiler.AddSourceLocation( fileSystem );
		compiler.MarkForRecompile();
		await group.BuildAsync();
		Assert.IsTrue( compiler.Output.Successful, group.BuildResult.BuildDiagnosticsString() );

		return (group, compiler, compiler.Output.AssemblyData);
	}

	[TestMethod]
	public async Task AccessCheckedMountProject_LoadsSandboxed()
	{
		var (group, compiler, image) = await Compile( "mountsandboxprobe", accessCheck: true );
		using var _ = group;
		Assert.IsTrue( compiler.GetConfiguration().Whitelist, "mount projects compile with the access check" );

		var assembly = Sandbox.Mounting.Directory.LoadProjectAssembly( compiler, image );

		Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( assembly ) ), "access-checked mount code loaded into a trusted context" );
		Assert.AreNotSame( ArrayPool<byte>.Shared, assembly.GetType( "MountProbe" ).GetMethod( "Pool" ).Invoke( null, null ), "the runtime treats the mount's code as trusted" );
	}

	// A project built without the access check is trusted, as PackageLoader has it (ActivePackage.IsUncheckedAssembly)
	[TestMethod]
	public async Task UncheckedMountProject_LoadsTrusted()
	{
		var (group, compiler, image) = await Compile( "mountuncheckedprobe", accessCheck: false );
		using var _ = group;

		var assembly = Sandbox.Mounting.Directory.LoadProjectAssembly( compiler, image );

		Assert.IsFalse( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( assembly ) ) );
		Assert.AreSame( ArrayPool<byte>.Shared, assembly.GetType( "MountProbe" ).GetMethod( "Pool" ).Invoke( null, null ) );
	}
}
