// Run with sbox-cli run_csharp in a local Sandbox play session.
var player = Player.FindLocalPlayer();
if ( !Networking.IsHost || !player.IsValid() )
	throw new Exception( "Start a local game first." );

var original = new GameObject( true, "Test thruster" );
var copies = new List<GameObject>();

try
{
	var thruster = original.AddComponent<ThrusterEntity>();
	var empty = Json.Deserialize<ClientInput>( "{\"Key\":null,\"Action\":null}" );
	var legacy = Json.Deserialize<ClientInput>( "{\"Action\":\"Jump\"}" );

	if ( empty.Source != InputSource.Creator || legacy.Source != InputSource.Driver )
		throw new Exception( "Old tool defaults and saved keys need different sources." );

	thruster.Activate = new ClientInput { Source = empty.Source, Key = "k" };
	thruster.Reverse = legacy;

	// Constraints have their own owner on a child of the prop.
	var child = new GameObject( true, "Test constraint" ) { Parent = original };
	Ownable.Set( child, null );

	var data = DuplicationData.CreateFromObjects( [original], original.WorldTransform );
	var spawner = DuplicatorSpawner.FromJson( Json.Serialize( data ) );
	copies = await spawner.Spawn( original.WorldTransform, player );

	var copy = copies.Single();
	var pasted = copy.GetComponent<ThrusterEntity>();
	if ( copy.GetComponent<Ownable>()?.Owner != player.Network.Owner || original.GetComponent<Ownable>().IsValid() )
		throw new Exception( "Only the pasted object should belong to the player." );

	if ( copy.Children.Single().GetComponent<Ownable>()?.Owner != player.Network.Owner )
		throw new Exception( "The pasted constraint should belong to the player who pasted it." );

	if ( pasted.Activate.Source != InputSource.Creator || pasted.Activate.Key != "k" )
		throw new Exception( "Lost the creator key on paste." );

	if ( pasted.Reverse.Source != InputSource.Driver || pasted.Reverse.Action != "Jump" )
		throw new Exception( "Lost the driver action on paste." );

	return "Creator and Driver bindings survived duplication.";
}
finally
{
	foreach ( var copy in copies )
		copy.Destroy();

	original.Destroy();
}
