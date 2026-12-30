namespace Editor;

public static partial class EditorUtility
{
	/// <summary>
	/// Load a project settings file
	/// </summary>
	public static T LoadProjectSettings<T>( string filename ) where T : ConfigData, new()
	{
		var txt = FileSystem.ProjectSettings.ReadAllText( $"/{filename}" );
		var config = new T();

		if ( string.IsNullOrEmpty( txt ) )
			return config;

		config.Deserialize( txt );
		return config;
	}

	/// <summary>
	/// Save a project settings file
	/// </summary>
	public static void SaveProjectSettings<T>( T data, string filename ) where T : ConfigData, new()
	{
		FileSystem.ProjectSettings.WriteJson( $"/{filename}", data.Serialize() );
	}

	/// <summary>
	/// Tags shown by the collision matrix editor: solid, trigger, every tag with a default,
	/// and every tag that only appears in a pair rule.
	/// </summary>
	public static string[] GetCollisionMatrixTags( Sandbox.Physics.CollisionRules rules )
	{
		// Defaults are looked up by exact key, so every spelling needs its own entry to stay editable
		var tags = new[] { "solid", "trigger" }.Concat( rules.Defaults.Keys ).Distinct().ToList();

		// Pair rules still apply in game even when the tag has no default, so show them too.
		// Pairs ignore case, so any existing spelling of the tag already covers them.
		foreach ( var tag in rules.Pairs.Keys.SelectMany( x => x ) )
		{
			if ( !tags.Contains( tag, System.StringComparer.OrdinalIgnoreCase ) )
				tags.Add( tag );
		}

		return tags.ToArray();
	}

	/// <summary>
	/// Reads the rule set for a pair of tags in the collision matrix, or unset if there isn't one.
	/// Ignores case and order, so it finds the rule however the config spells it.
	/// </summary>
	public static Sandbox.Physics.CollisionRules.Result GetCollisionPair( Sandbox.Physics.CollisionRules rules, string left, string right )
	{
		return rules.Pairs.GetValueOrDefault( (left, right) );
	}

	/// <summary>
	/// Sets the rule for a pair of tags in the collision matrix. Ignores case and order, so an
	/// existing rule is updated rather than duplicated.
	/// </summary>
	public static void SetCollisionPair( Sandbox.Physics.CollisionRules rules, string left, string right, Sandbox.Physics.CollisionRules.Result rule )
	{
		rules.Pairs[(left, right)] = rule;
	}

	/// <summary>
	/// Removes a tag from the collision rules, including its default and every pair rule that uses it.
	/// Pair rules ignore case. Only the default with this exact spelling is removed, because other
	/// spellings are separate entries in the matrix.
	/// </summary>
	public static void RemoveCollisionTag( Sandbox.Physics.CollisionRules rules, string tag )
	{
		// Pair.Contains ignores case
		foreach ( var pair in rules.Pairs.Keys.Where( x => x.Contains( tag ) ).ToArray() )
		{
			rules.Pairs.Remove( pair );
		}

		rules.Defaults.Remove( tag );
	}
}
