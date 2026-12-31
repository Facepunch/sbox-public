namespace Editor;

/// <summary>
/// Lets all tools know about any engine / game entities.
/// </summary>
public static partial class GameData
{
	/// <summary>
	/// The classes the engine's .fgd files define. A managed class of the same name replaces one.
	/// </summary>
	static List<MapClass> EngineClasses { get; set; } = [];

	/// <summary>
	/// Replaced rather than changed, so that model compiles can read it on their own threads.
	/// </summary>
	internal static List<MapClass> InternalEntityClasses { get; set; } = [];

	/// <summary>
	/// A list of all entity classes exposed to tools.
	/// </summary>
	public static IReadOnlyList<MapClass> EntityClasses => InternalEntityClasses;

	/// <summary>
	/// This is called one time only when tools are first initialized. It reads the entities and model events left in
	/// .fgd files.
	/// </summary>
	internal static void Initialize()
	{
		EngineClasses = DefinitionFile.Read(
			EngineFileSystem.CoreContent.GetFullPath( "/fgd/s&box.fgd" ),
			EngineFileSystem.CoreContent.GetFullPath( "/fgd/models_base.fgd" ) );

		foreach ( var mapClass in EngineClasses )
		{
			mapClass.DisplayName = mapClass.Name switch
			{
				"worldspawn" => "World",
				"path_model" => "Model Path",
				"path_trajectory" => "Trajectory Path",
				"cable_static" => "Static Cable",
				"cable_dynamic" => "Dynamic Cable",
				_ => mapClass.Name
			};
		}

		InternalEntityClasses = [.. EngineClasses.Where( x => x.IsPointClass || x.IsSolidClass || x.IsPathClass || x.IsCableClass )];
	}

	/// <summary>
	/// The class models use for their game data, break commands or animation events of this name, or null.
	/// </summary>
	internal static MapClass FindClass( string name ) =>
		InternalEntityClasses.FirstOrDefault( x => x.Name == name ) ?? EngineClasses.FirstOrDefault( x => x.Name == name );

	public static IReadOnlyList<MapClass> ModelDataClasses =>
		[.. InternalEntityClasses.Where( x => x.ClassType == GameDataClassType.ModelGameData )];
}
