using System.Runtime.CompilerServices;
namespace Sandbox;

internal static class ProjectConfigEngineExtensions
{
	internal static Compiler.Configuration GetCompileSettings( this DataModel.ProjectConfig config )
	{
		if ( !config.TryGetMeta<Compiler.Configuration>( "Compiler", out var compilerSettings ) )
		{
			compilerSettings = new Compiler.Configuration();
		}

		compilerSettings.Clean();

		return compilerSettings;
	}

	[ModuleInitializer]
	internal static void Initialize()
	{
		ProjectDataServices.JsonOptions = static () => Json.options;
		ProjectDataServices.Serialize = static config => Json.SerializeAsObject( config ).ToJsonString( Json.options );
	}
}
