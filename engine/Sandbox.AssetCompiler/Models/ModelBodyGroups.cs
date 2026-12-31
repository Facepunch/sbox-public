namespace Sandbox.AssetCompiler.Models;

/// <summary>A model's body groups: parts of it that games can change, each with some choices of what's drawn.</summary>
sealed class ModelBodyGroups
{
	const int MaxChoices = 64;

	/// <summary>How many groups there are.</summary>
	public int Count { get; private set; }

	/// <summary>Every choice of every group. A mesh has a bit for each it's in.</summary>
	public List<string> Choices { get; } = [];

	/// <summary>The choices that are made to begin with, a bit for each.</summary>
	public ulong Default { get; private set; } = ulong.MaxValue;

	/// <summary>Groups that people aren't shown.</summary>
	public List<string> Hidden { get; } = [];

	/// <summary>Reads a document's groups, and says which choices each mesh is in.</summary>
	public ModelBodyGroups( ModelContents model, IReadOnlyList<BuiltMesh> meshes )
	{
		var groups = model.Document.In( "BodyGroupList", "BodyGroup" ).ToArray();
		Count = groups.Length;
		Hidden.AddRange( groups.Where( x => x.Data.GetBool( "hidden_in_tools" ) ).Select( x => x.Name ) );
		if ( !groups.Any( x => ChoicesOf( x ).Any() ) ) return;

		Default = 0;
		foreach ( var mesh in meshes ) mesh.Choices = 0;
		foreach ( var group in groups )
		{
			foreach ( var (index, choice) in ChoicesOf( group ).Index() )
			{
				var bit = AddChoice( $"{group.Name}_@{index}" );
				if ( index == 0 ) Default |= bit;
				foreach ( var name in choice.Data.GetArray( "meshes" ).Select( x => x.AsString() ) )
				{
					if ( meshes.FirstOrDefault( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ) is not { } mesh ) model.Warning( $"There's no mesh called \"{name}\"", group );
					else if ( mesh.Choices != 0 ) model.Warning( $"The mesh \"{name}\" is in a body group already", group );
					else mesh.Choices = bit;
				}
			}
		}
		if ( Choices.Count > MaxChoices ) model.Warning( $"There are {Choices.Count} choices in all, and only {MaxChoices} work", groups[^1] );

		// Everything else is always there, which takes a choice that's never changed
		ulong always = 0;
		foreach ( var mesh in meshes.Where( x => x.Choices == 0 ) )
		{
			if ( always == 0 ) Default |= always = AddChoice( "autodefault" );
			mesh.Choices = always;
			model.Warning( "It's in none of the body groups, so it's always drawn", mesh.Node );
		}

		static IEnumerable<ModelNode> ChoicesOf( ModelNode group ) => group.Below.Where( x => x.Is( "BodyGroupChoice" ) );
	}

	/// <summary>Returns its bit.</summary>
	ulong AddChoice( string name )
	{
		Choices.Add( name );
		return 1ul << (Choices.Count - 1);
	}
}
