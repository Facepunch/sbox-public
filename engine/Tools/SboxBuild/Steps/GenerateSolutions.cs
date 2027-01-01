using Facepunch.Native;
using static Facepunch.Constants;

namespace Facepunch.Steps;

/// <summary>
/// Step to generate the native Visual Studio projects and solutions from the *.build.cs files in src/ and engine/ThirdParty/
/// </summary>
internal class GenerateSolutions( BuildConfiguration configuration = BuildConfiguration.Developer, string module = null, string platform = null )
{
	internal ExitCode Run() => BuildDisplay.Run( "Generate native solutions", () =>
	{
		var options = new Options
		{
			Platform = platform ?? NativePlatform.Host().Name,
			Retail = configuration == BuildConfiguration.Retail,
			MemoryDebug = configuration == BuildConfiguration.DeveloperMemoryDebug,
			Buildbot = Utility.IsCi()
		};

		if ( options.MemoryDebug ) Log.Info( "Using Memory Debug settings (ASAN + allocation tracking)" );

		BuildDisplay.Status( $"Generate {options.Platform} projects and solutions" );
		if ( module is not null ) BuildDisplay.Detail( module );
		return Generate.Run( options, module ) ? ExitCode.Success : ExitCode.Failure;
	} );
}
