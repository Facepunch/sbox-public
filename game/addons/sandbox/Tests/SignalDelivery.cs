// Run with sbox-cli run_csharp in a local Sandbox play session.
if ( !Networking.IsHost || !Game.IsPlaying )
	throw new Exception( "Start a local game first." );

var src = new GameObject( true, "Signal test source" );
var dst = new GameObject( true, "Signal test target" );

try
{
	var button = src.AddComponent<ButtonEntity>();
	dst.AddComponent<Rigidbody>();
	var spot = dst.AddComponent<SpotLightEntity>();
	var point = dst.AddComponent<PointLightEntity>();
	var thruster = dst.AddComponent<ThrusterEntity>();
	thruster.Power = 0f;

	SignalOutput Wire( Component target, string input )
	{
		var output = new SignalOutput();
		output.Connections.Add( new SignalConnection { Target = target, Input = input } );
		return output;
	}

	// Bool property
	var toOn = Wire( spot, "On" );
	spot.On = false;
	toOn.Emit( button, true );
	if ( !spot.On ) throw new Exception( "Bool property input didn't turn on." );
	toOn.Emit( button, false );
	if ( spot.On ) throw new Exception( "Bool property input didn't turn off." );

	// Trigger methods
	var toTurnOn = Wire( spot, "TurnOn" );
	var toTurnOff = Wire( spot, "TurnOff" );
	toTurnOn.Emit( button, true );
	if ( !spot.On ) throw new Exception( "Trigger input didn't fire." );
	toTurnOn.Emit( button, true );
	toTurnOff.Emit( button );
	if ( spot.On ) throw new Exception( "Pulse didn't fire the trigger input." );
	toTurnOn.Emit( button, false );
	if ( spot.On ) throw new Exception( "A release fired the trigger input." );

	// Bool method
	var toToggle = Wire( point, "Toggle" );
	var was = point.On;
	toToggle.Emit( button, true );
	if ( point.On == was ) throw new Exception( "Bool method input didn't toggle." );
	toToggle.Emit( button, true );
	if ( point.On == was ) throw new Exception( "Bool method input toggled while held." );
	toToggle.Emit( button, false );
	toToggle.Emit( button, true );
	if ( point.On != was ) throw new Exception( "Bool method input didn't toggle back." );
	toToggle.Emit( button, false );

	// Float method
	var toThrust = Wire( thruster, "Activate" );
	toThrust.Emit( button, 0.75f );
	if ( thruster.ThrustAmount != 0.75f ) throw new Exception( "Float method input didn't get the value." );
	toThrust.Emit( button, 0f );

	// Retargeting a wire must not keep calling the old input
	var moved = toTurnOn.Connections[0];
	spot.On = false;
	moved.Input = "TurnOff";
	spot.On = true;
	toTurnOn.Emit( button, true );
	if ( spot.On ) throw new Exception( "A wire kept its old input after being pointed at another." );
	toTurnOn.Emit( button, false );

	// A wire that's on delivers every tick, so a delivery mustn't allocate
	const int count = 1000;
	void MustNotAllocate( string what, Action emit )
	{
		emit();
		var before = GC.GetAllocatedBytesForCurrentThread();
		for ( var i = 0; i < count; i++ ) emit();
		var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
		if ( bytes > 0 ) throw new Exception( $"{what} allocated {bytes / (double)count:0.#} bytes per delivery." );
	}

	MustNotAllocate( "A bool property input", () => toOn.Emit( button, true ) );
	MustNotAllocate( "A bool method input", () => toToggle.Emit( button, true ) );
	MustNotAllocate( "A float method input", () => toThrust.Emit( button, 0.5f ) );
	MustNotAllocate( "A trigger input", () => toTurnOn.Emit( button ) );
	MustNotAllocate( "An idle wire", () => toOn.Emit( button, false ) );

	return "Signals reached every kind of input without allocating.";
}
finally
{
	src.Destroy();
	dst.Destroy();
}
