
using Sandbox.DataModel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AddonTests
{
	[TestClass]
	public class TemplateTest
	{

		/// <summary>
		/// Compile the shipped game templates. There are no "tool"-type templates in
		/// game/templates/ anymore, so the old CompileToolTemplates compiled an empty
		/// group and passed vacuously - game templates are what actually ships.
		/// </summary>
		[TestMethod]
		public async Task CompileGameTemplates()
		{
			var templates = FindTemplates( "game" );
			Assert.AreNotEqual( 0, templates.Count, "No game templates were found - the test would pass vacuously" );

			var result = await CompileTemplates( templates );

			Assert.IsTrue( result );
		}

		/// <summary>
		/// Every template's startup scene exists, and everything its scenes use ships with the engine.
		/// </summary>
		[TestMethod]
		public void TemplateScenesUseShippedContent()
		{
			var templates = Path.Combine( Environment.CurrentDirectory, "templates" );
			var content = new[] { "core", "addons/base/Assets", "addons/citizen/Assets" }.Select( x => Path.Combine( Environment.CurrentDirectory, x ) ).ToArray();
			var missing = new List<string>();
			var scenes = Directory.GetFiles( templates, "*.scene", SearchOption.AllDirectories );
			Assert.AreNotEqual( 0, scenes.Length, "No template scenes were found" );

			foreach ( var project in Directory.GetFiles( templates, "*.sbproj", SearchOption.AllDirectories ) )
			{
				var config = System.Text.Json.JsonSerializer.Deserialize<ProjectConfig>( File.ReadAllText( project ) );
				var scene = config.GetMetaOrDefault<string>( "StartupScene", null );

				if ( !string.IsNullOrEmpty( scene ) && !File.Exists( Path.Combine( Path.GetDirectoryName( project ), "Assets", scene ) ) )
					missing.Add( $"{Path.GetRelativePath( templates, project )}: {scene}" );
			}

			foreach ( var scene in scenes )
			{
				var assets = Path.GetDirectoryName( Path.GetDirectoryName( scene ) );

				foreach ( Match match in Regex.Matches( File.ReadAllText( scene ), "\"([^\"\\s]+\\.(?:vmat|vmdl|vtex|vpcf|prefab|sound))\"" ) )
				{
					var path = match.Groups[1].Value;

					if ( !content.Append( assets ).Any( x => File.Exists( Path.Combine( x, path ) ) || File.Exists( Path.Combine( x, path + "_c" ) ) ) )
						missing.Add( $"{Path.GetRelativePath( templates, scene )}: {path}" );
				}
			}

			Assert.AreEqual( 0, missing.Count, string.Join( "\n", missing.Distinct() ) );
		}

		async Task<bool> CompileTemplates( List<ProjectConfig> projects )
		{
			CompileGroup group = new( "Test" );

			var i = 0;
			foreach ( var proj in projects )
			{
				var settings = new Compiler.Configuration();
				settings.Clean();

				var codePath = Path.Combine( proj.Directory.FullName, "Code" );
				var compiler = group.CreateCompiler( $"test{++i}", codePath, settings );

				if ( proj.Type == "game" )
				{
					compiler.GeneratedCode.AppendLine( $"global using static Sandbox.Internal.GlobalGameNamespace;" );
				}
			}

			await group.BuildAsync();
			return group.BuildResult.Success;
		}

		List<ProjectConfig> FindTemplates( string type )
		{
			var result = new List<ProjectConfig>();
			var addons = Directory.GetFiles( Path.Combine( Environment.CurrentDirectory, "templates" ), "*.sbproj", SearchOption.AllDirectories );

			foreach ( var addon in addons )
			{
				var json = File.ReadAllText( addon );
				var projectConfig = System.Text.Json.JsonSerializer.Deserialize<ProjectConfig>( json );
				projectConfig.Directory = new DirectoryInfo( Path.GetDirectoryName( addon ) );

				if ( projectConfig.Type != type )
					continue;

				result.Add( projectConfig );
			}

			return result;
		}

	}
}
