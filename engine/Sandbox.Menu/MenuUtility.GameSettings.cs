using Sandbox.DataModel;

namespace Sandbox;

public static partial class MenuUtility
{
	/// <summary>
	/// The settings a game offers when setting up a new game, from its ProjectSettings/GameSettings.config - the local
	/// project with this <paramref name="ident"/>, or else its installed workshop item. Null if it hasn't got the file,
	/// or it isn't on disk.
	/// </summary>
	public static List<GameSetting> GetGameSettings( string ident, ulong workshopId )
	{
		if ( Project.FindByIdent( ident ) is { } project )
			return GameSettingsConfig.Read( project.ProjectSettingsFileSystem );

		if ( workshopId != 0 && Sandbox.Storage.GetInstallInfo( workshopId ) is { IsInstalled: true } installed )
			return GameSettingsConfig.ReadInstalled( installed.InstallFolder );

		return null;
	}
}
