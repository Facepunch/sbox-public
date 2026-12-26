using System;
using System.Reflection;

namespace Editor;

public static partial class EditorUtility
{
	public static partial class Projects
	{
		/// <inheritdoc cref="Compile(Project, Compiler.Configuration, Action{string})"/>
		public static async Task<CompilerOutput[]> Compile( Project project, Action<string> logOutput )
			=> await Compile( project, project.Config.GetCompileSettings(), logOutput );

		/// <summary>
		/// Compiled a project ready to be published. Will return the compiled result and any CodeArchives
		/// </summary>
		internal static async Task<CompilerOutput[]> Compile( Project project, Compiler.Configuration compilerSettings, Action<string> logOutput )
		{
			if ( !project.CanPublishCode() )
			{
				logOutput?.Invoke( "This project publishes assets and .csx scripts only. C# and Razor code in Code will not be published." );
				return [];
			}

			bool isGame = project.Config.Type == "game";
			var codePath = project.GetCodePath();

			if ( !System.IO.Directory.Exists( codePath ) )
				return default;

			using CompileGroup compileGroup = new CompileGroup( "Publish" );

			compilerSettings.IgnoreFolders.Add( "editor" );
			compilerSettings.IgnoreFolders.Add( "unittest" );
			compilerSettings.ReleaseMode = Compiler.ReleaseMode.Release;
			compilerSettings.StripDisabledTextTrivia = true;

			var compiler = compileGroup.CreateCompiler( project.Package.CompilerName, codePath, compilerSettings );
			compiler.UseAbsoluteSourcePaths = false;

			// The project's Slang surfaces, so code that uses their classes compiles here like it does in the editor
			compiler.AdditionalFilesProvider = project.Compiler?.AdditionalFilesProvider;

			//Log.Info( $"Code Path: {addon.GetCodePath()}" );

			//
			// If we have a parent package, add it as a reference so we can resolve the parent's types.
			//
			AddParentPackageReference( project, compiler, logOutput );

			logOutput?.Invoke( $"Creating package.{project.Config.Org}.{project.Config.Ident} compiler" );
			logOutput?.Invoke( $"Compile path is {project.GetCodePath()}" );

			logOutput?.Invoke( $"Generating code.." );
			compiler.GeneratedCode.AppendLine( "global using static Sandbox.Internal.GlobalGameNamespace;" );

			// Required by razor
			compiler.GeneratedCode.AppendLine( "global using Microsoft.AspNetCore.Components;" );
			compiler.GeneratedCode.AppendLine( "global using Microsoft.AspNetCore.Components.Rendering;" );

			foreach ( var c in compileGroup.Compilers )
			{
				// important - this is what is used by the error system to determine which addon it came from
				// we really only want to set this metadata on assemblies that are being published, that way
				// we can skip reporting errors in addons that are being developed locally, and only get the
				// count of "in the wild" errors.

				c.GeneratedCode.AppendLine( $"[assembly: global::System.Reflection.AssemblyMetadata( \"AddonTitle\", {project.Config.Title.QuoteSafe()} )]" );
				c.GeneratedCode.AppendLine( $"[assembly: global::System.Reflection.AssemblyMetadata( \"AddonIdent\", {project.Config.Ident.QuoteSafe()} )]" );
				c.GeneratedCode.AppendLine( $"[assembly: global::System.Reflection.AssemblyMetadata( \"OrgIdent\", {project.Config.Org.QuoteSafe()} )]" );
				c.GeneratedCode.AppendLine( $"[assembly: global::System.Reflection.AssemblyMetadata( \"Ident\", {project.Config.FullIdent.QuoteSafe()} )]" );
				c.GeneratedCode.AppendLine( $"[assembly: global::System.Reflection.AssemblyMetadata( \"EngineVersion\", {Sandbox.Engine.Protocol.Api.ToString().QuoteSafe()} )]" );
				c.GeneratedCode.AppendLine( $"[assembly: global::System.Reflection.AssemblyMetadata( \"EngineMinorVersion\", {1.ToString().QuoteSafe()} )]" );
			}

			logOutput?.Invoke( $"Building.." );
			await compileGroup.BuildAsync();

			logOutput?.Invoke( $"Done.." );

			if ( !compiler.BuildSuccess )
			{
				logOutput?.Invoke( $"COMPILE FAILED!!" );
				logOutput?.Invoke( $"" );
				logOutput?.Invoke( compileGroup.BuildResult.BuildDiagnosticsString() );
				logOutput?.Invoke( $"" );

				throw new System.InvalidOperationException( "Compiling failed. Can't continue." );
			}

			logOutput?.Invoke( $"Success!" );

			return compileGroup.BuildResult.Output.ToArray();

		}

		/// <summary>
		/// If the project (or the current project) specifies a parent package, add it as a
		/// compile-time reference so the compiler can resolve the parent's types.
		/// </summary>
		private static void AddParentPackageReference( Project project, Compiler compiler, Action<string> logOutput )
		{
			var parentPackage = project.Config.GetMetaOrDefault<string>( "ParentPackage", null )
				?? Project.Current?.Config.GetMetaOrDefault<string>( "ParentPackage", null );

			if ( string.IsNullOrWhiteSpace( parentPackage ) )
				return;

			if ( !Package.TryParseIdentParts( parentPackage, out var parentParts ) )
				return;

			var currentAp = Project.Current is not null
				? PackageManager.Find( Project.Current.Config.FullIdent )
				: null;

			if ( currentAp is null )
			{
				logOutput?.Invoke( $"Warning: Could not find ActivePackage to resolve parent package '{parentPackage}'" );
				return;
			}

			var referenceName = $"package.{parentParts.org}.{parentParts.package}";
			if ( currentAp.Lookup( referenceName ) is null )
			{
				logOutput?.Invoke( $"Warning: Could not resolve parent package reference '{parentPackage}', skipping" );
				return;
			}

			compiler.Group.ReferenceProvider = currentAp;
			compiler.AddReference( referenceName );
			logOutput?.Invoke( $"Added parent package reference: {parentPackage}" );
		}

		/// <summary>
		/// Resolve a compiler from an assembly, using the assembly name
		/// </summary>
		public static Compiler ResolveCompiler( Assembly assembly )
		{
			return Project.ResolveCompiler( assembly );
		}
	}
}
