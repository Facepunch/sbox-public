using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace DesktopTests;

[TestClass]
public class DependencyTests
{
	static readonly HashSet<string> Forbidden = new( StringComparer.OrdinalIgnoreCase )
	{
		"Borealis", "Borealis.Backend", "Borealis.Source2", "Borealis.Slang", "Sandbox.Engine", "Sandbox.AppSystem",
		"Sandbox.Tools", "Sandbox.Compiling", "Sandbox.Services", "Refit", "protobuf-net", "protobuf-net.Core", "Sandbox.Hotload", "Sandbox.Rendering", "Sandbox.Navigation",
		"Sandbox.GameInstance", "Sandbox.Menu", "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp"
	};
	static bool IsForbidden( string name ) => Forbidden.Contains( name ) || name.StartsWith( "Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase );

	[TestMethod]
	public void NormalLauncherRuntimeAssetsExcludeTheSceneAndCompiler()
	{
		var root = new DirectoryInfo( AppContext.BaseDirectory );
		while ( root is not null && !File.Exists( Path.Combine( root.FullName, "engine", "Sandbox-Engine.slnx" ) ) ) root = root.Parent;
		Assert.IsNotNull( root, "Run the launcher dependency check from the repository." );
		var configuration = typeof( DependencyTests ).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>().Configuration;
		var assetsPath = Path.Combine( root.FullName, "engine", "bin", "obj", configuration, "Sbox-Launcher", "project.assets.json" );
		Assert.IsTrue( File.Exists( assetsPath ), $"Build the normal launcher with SboxBuild before checking its runtime closure: {assetsPath}" );
		using var assets = JsonDocument.Parse( File.ReadAllText( assetsPath ) );
		foreach ( var target in assets.RootElement.GetProperty( "targets" ).EnumerateObject() )
		{
			var runtimeAssemblies = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			foreach ( var library in target.Value.EnumerateObject() )
			{
				if ( library.Value.TryGetProperty( "runtime", out var runtime ) )
					foreach ( var asset in runtime.EnumerateObject() ) Check( asset.Name, library.Name );
				if ( library.Value.TryGetProperty( "runtimeTargets", out var runtimeTargets ) )
					foreach ( var asset in runtimeTargets.EnumerateObject() )
						if ( asset.Value.TryGetProperty( "assetType", out var assetType ) && assetType.GetString() == "runtime" ) Check( asset.Name, library.Name );
			}
			Assert.IsTrue( runtimeAssemblies.Contains( "Sandbox.Desktop" ), $"The normal launcher runtime graph is missing from {target.Name}." );
			Assert.IsTrue( runtimeAssemblies.Contains( "Borealis.Drawing" ) && runtimeAssemblies.Contains( "Borealis.ShaderRuntime" ), "The runtime closure must include the transitive drawing and shader tiers." );

			void Check( string path, string library )
			{
				if ( !path.EndsWith( ".dll", StringComparison.OrdinalIgnoreCase ) ) return;
				var name = Path.GetFileNameWithoutExtension( path );
				Assert.IsFalse( IsForbidden( name ), $"Normal launcher runtime dependency crossed into a higher tier: {target.Name} -> {library} -> {path}" );
				runtimeAssemblies.Add( name );
			}
		}
	}

	[DataTestMethod]
	[DataRow( "Borealis.Content" )]
	[DataRow( "Borealis.Shaders" )]
	[DataRow( "Borealis.Drawing" )]
	[DataRow( "Borealis.ShaderRuntime" )]
	[DataRow( "Sandbox.Graphics" )]
	[DataRow( "Sandbox.UI" )]
	[DataRow( "Sandbox.Desktop" )]
	[DataRow( "Sandbox.Projects" )]
	[DataRow( "Sandbox.Services.Public" )]
	public void CompleteDependencyGraphStaysBelowTheSceneAndCompiler( string root )
	{
		var visited = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var pending = new Queue<(Assembly Assembly, string Route)>();
		pending.Enqueue( (Assembly.Load( root ), root) );
		while ( pending.TryDequeue( out var item ) )
		{
			if ( !visited.Add( item.Assembly.GetName().Name ) ) continue;
			foreach ( var reference in item.Assembly.GetReferencedAssemblies() )
			{
				var route = $"{item.Route} -> {reference.Name}";
				Assert.IsFalse( IsForbidden( reference.Name ), $"Drawing dependency crossed into a higher tier: {route}" );
				if ( !visited.Contains( reference.Name ) ) pending.Enqueue( (Assembly.Load( reference ), route) );
			}
		}
		Assert.IsTrue( visited.Count > 1, "The assertion must walk transitive dependencies." );
		AssertStandaloneProcess();
	}

	internal static void AssertStandaloneProcess()
	{
		foreach ( var assembly in AppDomain.CurrentDomain.GetAssemblies() )
			Assert.IsFalse( IsForbidden( assembly.GetName().Name ), $"Standalone drawing loaded {assembly.GetName().Name}." );

		using var process = Process.GetCurrentProcess();
		foreach ( ProcessModule module in process.Modules )
		{
			var name = module.ModuleName;
			Assert.IsFalse( name.Contains( "slang-compiler", StringComparison.OrdinalIgnoreCase ) || name.Contains( "spirv_optimizer", StringComparison.OrdinalIgnoreCase ), $"Standalone drawing loaded the native shader compiler: {name}" );
		}
	}
}
