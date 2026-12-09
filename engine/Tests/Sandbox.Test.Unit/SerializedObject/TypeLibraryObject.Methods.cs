using System;

namespace SerializedObjectTests;


public partial class SerializedObjectTest
{
	private sealed class OptionalButton
	{
		internal int Calls;

		/// <summary>
		/// Records the default argument supplied by the inspector.
		/// </summary>
		[Button]
		public void Apply( int amount = 2 ) => Calls += amount;
	}

	private sealed class RequiredButton
	{
		/// <summary>
		/// Shares the button name but requires an explicit clothing argument.
		/// </summary>
		[Button]
		public void Apply( string clothing ) { }
	}

	/// <summary>
	/// A multi-selection can only invoke a button if every selected method accepts zero arguments.
	/// </summary>
	[TestMethod]
	public void InspectorButtonArguments()
	{
		var first = new OptionalButton();
		var second = new OptionalButton();
		var selection = new MultiSerializedObject();
		selection.Add( typeLibrary.GetSerializedObject( first ) );
		selection.Add( typeLibrary.GetSerializedObject( second ) );
		selection.Rebuild();

		var button = selection.GetProperty( nameof( OptionalButton.Apply ) );
		Assert.IsNull( button.RequiredParameterName );
		foreach ( var method in button.MultipleProperties )
		{
			method.Invoke();
		}
		Assert.AreEqual( 2, first.Calls );
		Assert.AreEqual( 2, second.Calls );

		var required = typeLibrary.GetSerializedObject( new RequiredButton() );
		Assert.AreEqual( "clothing", required.GetProperty( nameof( RequiredButton.Apply ) ).RequiredParameterName );
		selection.Add( required );
		selection.Rebuild();
		Assert.AreEqual( "clothing", selection.GetProperty( nameof( OptionalButton.Apply ) ).RequiredParameterName );
	}

	[TestMethod]
	public void InvokeMethod()
	{
		var source = new MyClass();
		source.String = "Banana";
		source.Color = Color.Green;

		var obj = typeLibrary.GetSerializedObject( source );

		foreach ( var property in obj )
		{
			Console.WriteLine( $"{property.Name} = {property.GetValue<string>()}" );
		}

		var method = obj.Single( x => x.Name == "SetColorRed" );

		Assert.IsNull( method.RequiredParameterName );
		method.Invoke();

		Assert.AreEqual( source.Color, Color.Red );
	}
}
