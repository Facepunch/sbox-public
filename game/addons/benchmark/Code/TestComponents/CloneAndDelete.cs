public sealed class CloneAndDelete : Component
{
	[Property] public GameObject Prefab { get; set; }
	[Property] public int Amount { get; set; } = 1000;

	List<GameObject> spawned = new();

	protected override void OnUpdate()
	{
		foreach ( var go in spawned )
			go.DestroyImmediate();

		for ( int i = 0; i < Amount; i++ )
		{
			var go = Prefab.Clone( Vector3.Random * 1000 );
			spawned.Add( go );
		}
	}
}
