using Sandbox.Mapping;
using System.Linq;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// Button events receive the supplied object and keep typed null and boxed value arguments usable.
	/// </summary>
	[TestMethod]
	public void DooEventInputs()
	{
		scene = new Scene();
		using var scope = scene.Push();
		var owner = scene.CreateObject().Components.Create<Button>();
		var user = scene.CreateObject();
		owner.OnTurnedOn = new() { Source = "user.Name = \"Pressed\";" };
		owner.TurnOn( user );
		Assert.AreEqual( "Pressed", user.Name );

		var script = new Doo { Source = "if ( missing == null && amount == 2 ) user.Name = \"Typed\";" };
		owner.RunDoo( script, args =>
		{
			args.SetArgument<GameObject>( "missing", null );
			args.SetArgument( "amount", (object)2 );
			args.SetArgument( "user", user );
			args.SetArgument( "unused", true );
		} );
		Assert.AreEqual( "Typed", user.Name );
	}

	/// <summary>
	/// The same event source binds this to the button running it, including members specific to Button.
	/// </summary>
	[TestMethod]
	public void DooBindsThisToTheRunningComponent()
	{
		scene = new Scene();
		using var scope = scene.Push();
		var first = scene.CreateObject().Components.Create<Button>();
		var second = scene.CreateObject().Components.Create<Button>();
		var user = scene.CreateObject();
		var script = new Doo { Source = "if ( this.Scene == user.Scene ) { this.MoveTarget = user; this.Enabled = false; }" };

		first.RunDoo( script, args => args.SetArgument( "user", user ) );
		Assert.AreSame( user, first.MoveTarget );
		Assert.IsFalse( first.Enabled );
		Assert.IsTrue( second.Enabled );

		second.RunDoo( script, args => args.SetArgument( "user", first.GameObject ) );
		Assert.AreSame( first.GameObject, second.MoveTarget );
		Assert.IsFalse( second.Enabled );
		Assert.AreSame( user, first.MoveTarget );
	}

	/// <summary>
	/// Editor completions use the concrete receiver and retain the mapper's original text offsets.
	/// </summary>
	[TestMethod]
	public void DooReceiverCompletions()
	{
		const string source = "var label = \"this\"; /* this */ var @this = 2; this.Enabled = false; this.MoveT";
		var analysis = context.Scripting.Analyze( source, [], typeof( Button ) );
		Assert.AreEqual( source, analysis.Source );
		var completions = analysis.GetCompletions( source.Length );
		Assert.IsTrue( completions.Items.Any( item => item.InsertText == "MoveTarget" ) );
		Assert.AreEqual( new Script.SourceSpan( source.Length - 5, 5 ), completions.ReplacementSpan );
		int receiverStart = source.LastIndexOf( "this.", System.StringComparison.Ordinal );
		Assert.AreEqual( Script.TokenKind.Keyword, analysis.GetToken( receiverStart )?.Kind );
		Assert.AreEqual( typeof( Button ), analysis.GetSymbol( receiverStart )?.Type );

		var afterDot = context.Scripting.Analyze( "this.", [], typeof( Button ) ).GetCompletions( 5 );
		Assert.IsTrue( afterDot.Items.Any( item => item.InsertText == "Enabled" ) );
		Assert.IsTrue( afterDot.Items.Any( item => item.InsertText == "MoveTarget" ) );
	}

	/// <summary>
	/// A class declared inside an event retains its own receiver and an escaped local named @this stays independent.
	/// </summary>
	[TestMethod]
	public void DooReceiverScope()
	{
		scene = new Scene();
		using var scope = scene.Push();
		var button = scene.CreateObject().Components.Create<Button>();
		var script = new Doo { Source = """
			class Counter { public int Value; public int Read() { return this.Value; } }
			var @this = new Counter();
			@this.Value = 4;
			this.ResetTime = @this.Read();
			""" };
		button.RunDoo( script );
		Assert.AreEqual( 4f, button.ResetTime );
	}

	/// <summary>
	/// Old nested clone, wait and log blocks become runnable source and retain their scene reference on save.
	/// </summary>
	[TestMethod]
	public void DooBlockConversion()
	{
		scene = new Scene();
		using var scope = scene.Push();
		var owner = scene.CreateObject().Components.Create<Button>();
		var template = scene.CreateObject();
		template.Name = "Microwave";
		var legacy = new Doo
		{
			Body = [new Doo.ForBlock
			{
				StartValue = Literal( 0 ), EndValue = Literal( 2 ), JumpValue = Literal( 1 ),
				Body = [
					new Doo.InvokeBlock { Member = "Sandbox.Doo+Methods.GameObjectClone", Arguments = [Literal( template ), Literal( true ), Literal( false )], ReturnVariable = "clone" },
					new Doo.DelayBlock { Seconds = Literal( 0f ) },
					new Doo.InvokeBlock { Member = "Sandbox.Doo+Methods.LogInfo", Arguments = [new Doo.VariableExpression { VariableName = "clone" }] },
					new Doo.SetBlock { VariableName = "g_result", Value = new Doo.VariableExpression { VariableName = "CLONE" } }
				]
			}, new Doo.ReturnBlock(), new Doo.SetBlock { VariableName = "g_result", Value = Literal( false ) }]
		};

		var script = Json.Deserialize<Doo>( Json.Serialize( legacy ) );
		Assert.IsTrue( legacy.TryConvertToScript( out _, out var error ), error );
		Assert.IsNotNull( script.Source );
		StringAssert.Contains( script.Source, "await " );
		var saved = Json.Serialize( script );
		StringAssert.Contains( saved, "\"source\"" );
		Assert.IsFalse( saved.Contains( "\"body\"" ) );
		script = Json.Deserialize<Doo>( saved );
		owner.RunDoo( script );
		for ( int i = 0; i < 10 && owner.IsRunningDoo( script ); ++i ) context.Scripting.Tick();
		var clone = DooEngine.Get( scene ).GetGlobalVariable( "g_result" ) as GameObject;
		Assert.IsNotNull( clone );
		Assert.AreNotSame( template, clone );
		Assert.AreEqual( 3, scene.GetAllObjects( true ).Count( go => go.Name.StartsWith( "Microwave" ) ) );
	}

	static Doo.LiteralExpression Literal( Variant value ) => new() { LiteralValue = value };

	/// <summary>
	/// A duplicated button opens the assigned external door and turns on its own copy of a light.
	/// </summary>
	[TestMethod]
	public void DooSceneReferencesOnClonedButton()
	{
		scene = new Scene();
		using var scope = scene.Push();
		var button = scene.CreateObject().Components.Create<Button>();
		var door = scene.CreateObject().Components.Create<Door>();
		var lightObject = scene.CreateObject();
		lightObject.Parent = button.GameObject;
		var light = lightObject.Components.Create<PointLight>();
		light.Enabled = false;
		var user = scene.CreateObject();
		button.OnTurnedOn = new Doo
		{
			Source = "door.Open( user ); light.Enabled = true;",
			Inputs = [
				new() { Name = "door", TypeName = typeof( Door ).FullName, Target = door },
				new() { Name = "light", TypeName = typeof( PointLight ).FullName, Target = light }
			]
		};

		var clone = button.GameObject.Clone();
		var copy = clone.Components.Get<Button>();
		var copiedLight = clone.Children.Single().Components.Get<PointLight>( FindMode.EverythingInSelf );
		Assert.AreSame( door, copy.OnTurnedOn.Inputs[0].Target.Value );
		Assert.AreSame( copiedLight, copy.OnTurnedOn.Inputs[1].Target.Value );
		scene.GameTick();
		Assert.AreEqual( Door.DoorState.Closed, door.State );
		copy.TurnOn( user );
		Assert.AreEqual( Door.DoorState.Opening, door.State );
		Assert.IsTrue( copiedLight.Enabled );
		Assert.IsFalse( light.Enabled );
	}

	/// <summary>
	/// Unassigned component slots keep their type through a save and event arguments take precedence.
	/// </summary>
	[TestMethod]
	public void DooUnassignedSceneReference()
	{
		scene = new Scene();
		using var scope = scene.Push();
		var button = scene.CreateObject().Components.Create<Button>();
		var user = scene.CreateObject();
		var script = new Doo
		{
			Source = "if ( door != null ) door.Open( user ); else user.Name = \"No door\";",
			Inputs = [
				new() { Name = "door", TypeName = typeof( Door ).FullName },
				new() { Name = "user", TypeName = typeof( GameObject ).FullName, Target = button.GameObject }
			]
		};

		button.OnTurnedOn = Json.Deserialize<Doo>( Json.Serialize( script ) );
		Assert.AreEqual( typeof( Door ), button.OnTurnedOn.Inputs[0].Type );
		button.TurnOn( user );
		Assert.AreEqual( "No door", user.Name );
	}

	/// <summary>
	/// Overlapping invocations keep their own event inputs across an actual suspension.
	/// </summary>
	[TestMethod]
	public void DooConcurrentInputs()
	{
		scene = new Scene();
		using var scope = scene.Push();
		var owner = scene.CreateObject().Components.Create<Button>();
		var first = scene.CreateObject();
		var second = scene.CreateObject();
		var gate = new TaskCompletionSource();
		var script = new Doo { Source = "async Task Apply() { await gate; this.MoveTarget = user; user.Name = label; } return Apply();" };

		void Start( GameObject user, string label )
		{
			owner.RunDoo( script, args =>
			{
				args.SetArgument( "gate", gate.Task );
				args.SetArgument( "user", user );
				args.SetArgument( "label", label );
			} );
		}

		Start( first, "First input" );
		Start( second, "Second input" );
		Assert.IsTrue( owner.IsRunningDoo( script ) );
		gate.SetResult();
		// A shared task can queue its awaiters separately. Pump until both have actually resumed.
		Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () =>
		{
			context.TickScripting();
			return first.Name == "First input" && second.Name == "Second input";
		}, System.TimeSpan.FromSeconds( 2 ) ) );
		Assert.IsTrue( owner.MoveTarget == first || owner.MoveTarget == second );
		Assert.AreEqual( "First input", first.Name );
		Assert.AreEqual( "Second input", second.Name );
	}

	/// <summary>
	/// Stopping a converted delay prevents the following block from changing scene state.
	/// </summary>
	[TestMethod]
	public void DooStopConvertedDelay()
	{
		scene = new Scene();
		using var scope = scene.Push();
		var owner = scene.CreateObject().Components.Create<Button>();
		var legacy = new Doo
		{
			Body = [
			new Doo.DelayBlock { Seconds = Literal( 600f ) },
			new Doo.SetBlock { VariableName = "g_finished", Value = Literal( true ) }
		]
		};
		Assert.IsTrue( legacy.TryConvertToScript( out var script, out var error ), error );
		owner.RunDoo( script );
		Assert.IsTrue( owner.IsRunningDoo( script ) );
		owner.StopDoo( script );
		context.TickScripting();
		Assert.IsFalse( owner.IsRunningDoo( script ) );
		Assert.IsNull( DooEngine.Get( scene ).GetGlobalVariable( "g_finished" ) );
	}

	/// <summary>
	/// A method from an unavailable addon keeps its block payload through a load and save.
	/// </summary>
	[TestMethod]
	public void DooUnresolvedMethod()
	{
		var legacy = new Doo { Body = [new Doo.InvokeBlock { Member = "MissingAddonComponent.Activate" }] };
		var copy = Json.Deserialize<Doo>( Json.Serialize( legacy ) );
		Assert.IsFalse( copy.TryConvertToScript( out _, out var error ) );
		StringAssert.Contains( error, "MissingAddonComponent.Activate" );
		StringAssert.Contains( Json.Serialize( copy ), "MissingAddonComponent.Activate" );
	}
}
