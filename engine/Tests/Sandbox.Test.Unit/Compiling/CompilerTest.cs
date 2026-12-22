using System.IO;

namespace CompilingTests;

[TestClass]
[DoNotParallelize]
public partial class CompilerTest
{
	/// <summary>
	/// As simple as things could be. Create a compile group with a single compiler.
	/// </summary>
	[TestMethod]
	public async Task SingleCompiler()
	{
		bool compileSuccessCallback = false;

		var codePath = System.IO.Path.GetFullPath( "Data/code/base" );
		using var group = new CompileGroup( "Test" );
		group.OnCompileSuccess = () => compileSuccessCallback = true;

		var compilerSettings = new Compiler.Configuration();
		compilerSettings.Clean();

		var compiler = group.CreateCompiler( "test", codePath, compilerSettings );
		Assert.IsTrue( compiler.NeedsBuild );
		Assert.IsFalse( compileSuccessCallback );
		await group.BuildAsync();
		Assert.IsTrue( compileSuccessCallback );
		Assert.IsFalse( compiler.NeedsBuild );

		Assert.IsNotNull( group.BuildResult );
		Assert.IsTrue( group.BuildResult.Success, group.BuildResult.BuildDiagnosticsString() );
		Assert.AreEqual( group.BuildResult.Output.Count(), 1 );

		// test multiple compiles

		Assert.IsFalse( compiler.NeedsBuild );
		compiler.MarkForRecompile();
		Assert.IsTrue( compiler.NeedsBuild );

		await group.BuildAsync();

		Assert.IsFalse( compiler.NeedsBuild );
		Assert.AreEqual( group.BuildResult.Output.Count(), 1 );
	}

	[TestMethod]
	public async Task RecompileAfterCacheHitUsesNewerAssemblyVersion()
	{
		var codePath = Path.GetFullPath( "data/code/base" );
		var settings = new Compiler.Configuration { ReleaseMode = Compiler.ReleaseMode.Release };
		settings.Clean();

		using var producer = new CompileGroup( "Cache producer" );
		var source = producer.CreateCompiler( "test", codePath, settings );
		source.UseAbsoluteSourcePaths = false;
		source.PrepareCacheKey = true;
		Assert.IsTrue( await producer.BuildAsync(), producer.BuildResult.BuildDiagnosticsString() );

		var key = source.Output.CacheKey;

		// Simulate a DLL stamped by a build process that had already compiled more assemblies.
		var cachedVersion = new System.Version( 0, 0, source.Output.Version.Build + 5, 0 );
		source.GeneratedCode.AppendLine( $"[assembly: System.Reflection.AssemblyVersion(\"{cachedVersion}\")]" );
		source.MarkForRecompile();
		Assert.IsTrue( await producer.BuildAsync(), producer.BuildResult.BuildDiagnosticsString() );
		var cachedBytes = source.Output.AssemblyData;

		using var client = new CompileGroup( "Cache consumer" );
		var local = client.CreateCompiler( "test", codePath, settings );
		local.UseAbsoluteSourcePaths = false;
		var root = Directory.CreateTempSubdirectory();
		try
		{
			local.PrecompiledAssemblyPath = Path.Combine( root.FullName, "package.test.dll" );
			new CompilerOutput( source ) { CacheKey = key, AssemblyData = cachedBytes }.WritePrecompiled( root.FullName );
			Assert.IsTrue( await client.BuildAsync(), client.BuildResult.BuildDiagnosticsString() );
			CollectionAssert.AreEqual( cachedBytes, local.Output.AssemblyData );
			Assert.AreEqual( cachedVersion, local.Output.Version );

			local.MarkForRecompile();
			Assert.IsTrue( await client.BuildAsync(), client.BuildResult.BuildDiagnosticsString() );
			Assert.IsTrue( local.Output.Version > cachedVersion );
		}
		finally
		{
			root.Delete( true );
		}
	}

	/// <summary>
	/// A compiler can add a reference to itself, and it'll just get ignored
	/// </summary>
	[TestMethod]
	public async Task SelfReferencing()
	{
		bool compileSuccessCallback = false;

		var codePath = System.IO.Path.GetFullPath( "Data/code/base" );
		using var group = new CompileGroup( "Test" );
		group.OnCompileSuccess = () => compileSuccessCallback = true;

		var compilerSettings = new Compiler.Configuration();
		compilerSettings.Clean();

		var compiler = group.CreateCompiler( "test", codePath, compilerSettings );
		compiler.AddReference( compiler );

		Assert.IsTrue( compiler.NeedsBuild );
		Assert.IsFalse( compileSuccessCallback );
		await group.BuildAsync();
		Assert.IsTrue( compileSuccessCallback );
		Assert.IsFalse( compiler.NeedsBuild );

		Assert.IsNotNull( group.BuildResult );
		Assert.IsTrue( group.BuildResult.Success, group.BuildResult.BuildDiagnosticsString() );
		Assert.AreEqual( group.BuildResult.Output.Count(), 1 );
	}

	/// <summary>
	/// A bunch of unrelated compilers at the same time
	/// </summary>
	[TestMethod]
	public async Task MultipleUnrelatedCompilers()
	{
		bool compileSuccessCallback = false;

		var codePath = System.IO.Path.GetFullPath( "Data/code/base" );
		using var group = new CompileGroup( "Test" );
		group.OnCompileSuccess = () => compileSuccessCallback = true;

		var compilerSettings = new Compiler.Configuration();
		compilerSettings.Clean();

		for ( int i = 0; i < 7; i++ )
			group.CreateCompiler( $"test{i}", codePath, compilerSettings );

		Assert.IsFalse( compileSuccessCallback );
		await group.BuildAsync();
		Assert.IsTrue( compileSuccessCallback );
		Assert.IsFalse( group.IsBuilding );

		Assert.IsNotNull( group.BuildResult );
		Assert.IsTrue( group.BuildResult.Success, group.BuildResult.BuildDiagnosticsString() );
		Assert.AreEqual( group.BuildResult.Output.Count(), 7 );

		var randomCompiler = group.FindCompilerByPackageName( "test3" );

		// compiling without changes should do nothing
		await group.BuildAsync();
		Assert.IsFalse( group.IsBuilding );
		Assert.IsNotNull( group.BuildResult );
		Assert.IsTrue( group.BuildResult.Success, group.BuildResult.BuildDiagnosticsString() );
		Assert.AreEqual( group.BuildResult.Output.Count(), 7 );

		// Compiling should output only one compiler since they have no dependancies with each other
		randomCompiler.MarkForRecompile();
		await group.BuildAsync();
		Assert.IsFalse( group.IsBuilding );
		Assert.IsNotNull( group.BuildResult );
		Assert.IsTrue( group.BuildResult.Success, group.BuildResult.BuildDiagnosticsString() );
		Assert.AreEqual( group.BuildResult.Output.Count(), 1 );
	}

	/// <summary>
	/// One compiler needs another
	/// </summary>
	[TestMethod]
	public async Task DependantCompilers()
	{
		bool compileSuccessCallback = false;

		var codePath = System.IO.Path.GetFullPath( "Data/code/" );
		using var group = new CompileGroup( "Test" );
		group.OnCompileSuccess = () => compileSuccessCallback = true;

		var compilerSettings = new Compiler.Configuration();
		compilerSettings.Clean();

		var depnCompiler = group.CreateCompiler( $"depend", codePath + "/dependant", compilerSettings );
		var baseCompiler = group.CreateCompiler( $"base", codePath + "/base", compilerSettings );

		depnCompiler.AddReference( baseCompiler );

		Assert.IsFalse( compileSuccessCallback );
		await group.BuildAsync();

		Assert.IsTrue( group.BuildResult.Success, group.BuildResult.BuildDiagnosticsString() );
		Assert.IsTrue( compileSuccessCallback );
		Assert.AreEqual( group.BuildResult.Output.First().Compiler, baseCompiler );
		Assert.AreEqual( group.BuildResult.Output.Last().Compiler, depnCompiler );

		Assert.IsNotNull( group.BuildResult );
		Assert.AreEqual( group.BuildResult.Output.Count(), 2 );

		// Should only return what it's had to compile
		depnCompiler.MarkForRecompile();

		await group.BuildAsync();

		Assert.IsTrue( group.BuildResult.Success, group.BuildResult.BuildDiagnosticsString() );
		Assert.AreEqual( group.BuildResult.Output.Count(), 1 );

	}

	/// <summary>
	/// One compiler needs another
	/// </summary>
	[TestMethod]
	public async Task CyclicDependencies()
	{
		bool compileSuccessCallback = false;

		var codePath = System.IO.Path.GetFullPath( "Data/code/" );
		using var group = new CompileGroup( "Test" );
		group.OnCompileSuccess = () => compileSuccessCallback = true;

		var compilerSettings = new Compiler.Configuration();
		compilerSettings.Clean();

		var depnCompiler = group.CreateCompiler( $"depend", codePath + "/dependant", compilerSettings );
		var baseCompiler = group.CreateCompiler( $"base", codePath + "/base", compilerSettings );

		depnCompiler.AddReference( baseCompiler );
		baseCompiler.AddReference( depnCompiler );

		Assert.IsFalse( compileSuccessCallback );
		await Assert.ThrowsExceptionAsync<System.Exception>( () => group.BuildAsync() );

		Assert.IsFalse( group.BuildResult.Success, group.BuildResult.BuildDiagnosticsString() );
		Assert.IsFalse( compileSuccessCallback );

		Assert.IsNotNull( group.BuildResult );
		Assert.AreEqual( group.BuildResult.Output.Count(), 0 );

	}

	/// <summary>
	/// As simple as things could be. Create a compile group with a single compiler.
	/// </summary>
	[TestMethod]
	public async Task EditorFolders()
	{
		var codePath = System.IO.Path.GetFullPath( "Data/code/with_editor_folders" );
		using var group = new CompileGroup( "Test" );

		//
		// Game Dll
		//
		{
			var compilerSettings = new Compiler.Configuration();
			compilerSettings.IgnoreFolders.Add( "editor" ); // ignore editor folders
			compilerSettings.IgnoreFolders.Add( "unittest" ); // ignore editor folders
			group.CreateCompiler( "test", codePath, compilerSettings );
		}

		//
		// Editor Dlls
		//
		{
			int editorFolderId = 0;
			var editorFolders = System.IO.Directory.EnumerateDirectories( codePath, "editor", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0 } ).ToArray();
			if ( editorFolders.Count() > 0 )
			{
				var compilerSettings = new Compiler.Configuration { Whitelist = false };
				var compiler = group.CreateCompiler( $"test.editor{++editorFolderId}", editorFolders[0], compilerSettings );
				compiler.AddReference( "Sandbox.Tools" );
				compiler.AddReference( "package.test" );

				for ( int i = 0; i < editorFolders.Length; i++ )
				{
					if ( i == 0 ) continue;

					compiler.AddSourcePath( editorFolders[i] );
				}
			}
			foreach ( var folder in editorFolders )
			{
				System.Console.WriteLine( folder );


			}
			//var compilerSettings = new CompilerSettings();
			//compilerSettings.IgnoreFolders.Add( "editor" ); // ignore editor folders
			///group.CreateCompiler( "test", codePath, compilerSettings );
		}

		await group.BuildAsync();

		Assert.IsNotNull( group.BuildResult );
		Assert.IsTrue( group.BuildResult.Success, group.BuildResult.BuildDiagnosticsString() );

		// 1 editor, 1 game
		Assert.AreEqual( 2, group.BuildResult.Output.Count() );
	}

	/// <summary>
	/// A source file that can't be read (e.g. locked by an IDE mid-save) must not be silently left out
	/// of the build, or hotload will swap to an assembly missing its types and null out their instances.
	/// </summary>
	[TestMethod]
	public async Task UnreadableSourceFileFailsBuild()
	{
		var codePath = Path.Combine( Path.GetTempPath(), $"sbox_compiler_{System.Guid.NewGuid():N}" );
		Directory.CreateDirectory( codePath );

		try
		{
			var lockedFile = Path.Combine( codePath, "MyComponent.cs" );
			File.WriteAllText( lockedFile, "public class MyComponent { }" );
			File.WriteAllText( Path.Combine( codePath, "Other.cs" ), "public class Other { }" );

			using var group = new CompileGroup( "Test" );

			var compilerSettings = new Compiler.Configuration();
			compilerSettings.Clean();

			var compiler = group.CreateCompiler( "test", codePath, compilerSettings );

			await group.BuildAsync();
			Assert.IsTrue( group.BuildResult.Success, group.BuildResult.BuildDiagnosticsString() );

			compiler.MarkForRecompile();

			using ( new FileStream( lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None ) )
			{
				await group.BuildAsync();
			}

			Assert.IsTrue( compiler.Output.Diagnostics.Any( x => x.Id == "SB1001" && x.GetMessage().Contains( "MyComponent.cs" ) ), group.BuildResult.BuildDiagnosticsString() );
			Assert.IsFalse( group.BuildResult.Success, "Build succeeded without MyComponent.cs" );
		}
		finally
		{
			Directory.Delete( codePath, true );
		}
	}
}
