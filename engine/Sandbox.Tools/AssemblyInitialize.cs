global using Editor;
global using Sandbox;
global using Sandbox.Diagnostics;
global using System.Collections;
global using System.Collections.Generic;
global using System.Linq;
global using System.Threading.Tasks;
global using static Sandbox.Internal.GlobalGameNamespace;
global using static Sandbox.Internal.GlobalToolsNamespace;
using Sandbox.Engine;
using Sandbox.Internal;
using System.Reflection;



namespace Editor;

/// <summary>
/// Called before anything else. The only purpose of this is to give the engine the editor's tools.
/// We should not be doing anything else here.
/// </summary>
internal static class AssemblyInitialize
{
	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Usage", "CA2255", Justification = "Registers desktop host services before panel windows are created." )]
	[System.Runtime.CompilerServices.ModuleInitializer]
	internal static void InitializeDesktopCookies() => DesktopServices.WindowCookies = static () => Sandbox.Internal.GlobalToolsNamespace.EditorCookie;

	public static void Initialize()
	{
		IToolsDll.Current = new ToolsDll();
	}

	public static void InitializeUnitTest( System.Reflection.Assembly callingAssembly )
	{
		Initialize();

		var callerName = callingAssembly.GetName().Name;

		//
		// Set up TypeLibrary with data from our base assembly and game assemblies
		//

		Game.TypeLibrary = new TypeLibrary();
		Game.TypeLibrary.AddIntrinsicTypes();
		Game.TypeLibrary.AddAssembly( Assembly.Load( "Sandbox.System" ), false );
		Game.TypeLibrary.AddAssembly( Assembly.Load( "Sandbox.Engine" ), false );

		try
		{
			var gameDll = callerName.Replace( ".unittest", "" );
			var gameAssembly = Assembly.Load( gameDll );
			if ( gameAssembly is null ) System.Console.Error.Write( $"Couldn't find [{gameAssembly}.dll]" );

			Game.TypeLibrary.AddAssembly( Assembly.Load( "Base Library" ), true );
			Game.TypeLibrary.AddAssembly( Assembly.Load( gameDll ), true );
		}
		catch ( System.Exception )
		{
			// ignore - we can only load these dlls in unit tests in addon sln
		}

		Json.Initialize();
	}
}
