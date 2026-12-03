using Sandbox;
using System;

namespace Facepunch.ContentWorker;

/// <summary>
/// A content build worker (see ContentWorkerAppSystem):
///   contentworker [-compilers folder] -searchpaths ...
/// one asset compiled where it is, as the editor compiles one by itself:
///   contentworker [-compilers folder] -searchpaths ... -compile file
/// or the editor's built-in projects compiled once for a build's workers:
///   contentworker -compileprojects folder [-project game.sbproj] [-addonroots roots.json]
/// or cloud assets prepared for those roots before starting the compilers:
///   contentworker -fetchcloud roots.json [selected path]
/// </summary>
class Program
{
	/// <summary>
	/// Compiles project assemblies or runs content compilation jobs.
	/// </summary>
	[STAThread]
	public static int Main( string[] args )
	{
		var i = Array.IndexOf( args, "-fetchcloud" );
		if ( i >= 0 ) return ContentWorkerAppSystem.FetchCloudAssets( args[i + 1], i + 2 < args.Length ? args[i + 2] : null ) ? 0 : 1;

		i = Array.IndexOf( args, "-compileprojects" );
		if ( i >= 0 )
		{
			var projectIndex = Array.IndexOf( args, "-project" );
			var rootsIndex = Array.IndexOf( args, "-addonroots" );
			var project = projectIndex >= 0 ? args[projectIndex + 1] : null;
			var roots = rootsIndex >= 0 ? args[rootsIndex + 1] : null;
			return ContentWorkerAppSystem.CompileBuiltInProjects( args[i + 1], project, roots ) ? 0 : 1;
		}

		using var app = new ContentWorkerAppSystem();

		i = Array.IndexOf( args, "-compilers" );
		app.LoadCompilers( i >= 0 ? args[i + 1] : null );

		i = Array.IndexOf( args, "-compile" );
		if ( i >= 0 ) return app.Compile( args[i + 1] ) ? 0 : 1;

		return app.Serve();
	}
}
