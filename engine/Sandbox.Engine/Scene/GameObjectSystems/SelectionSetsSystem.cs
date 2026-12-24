namespace Sandbox;

/// <summary>
/// Stores editor selection sets on the scene so they serialize into SceneProperties/GameObjectSystems.
/// </summary>
[Expose]
public sealed class SelectionSetsSystem : GameObjectSystem
{
	[Property, Hide]
	public SelectionSetsData Data { get; set; } = new();

	public SelectionSetsSystem( Scene scene ) : base( scene )
	{
	}

	public sealed class SelectionSetsData
	{
		public List<SelectionSetEntry> SelectionSets { get; set; } = [];
	}

	public sealed class SelectionSetEntry
	{
		/// <summary>Sets are stored in tree order. Depth zero is a top-level set.</summary>
		public int Depth { get; set; }
		public string Name { get; set; } = string.Empty;
		/// <summary>Direct members. The editor also selects members of deeper rows up to the next sibling or ancestor.</summary>
		public List<Guid> ObjectIds { get; set; } = [];
		public bool Enabled { get; set; } = true;
	}
}
