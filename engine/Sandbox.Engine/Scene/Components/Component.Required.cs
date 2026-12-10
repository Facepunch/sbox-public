using Sandbox.Engine;
namespace Sandbox;

public partial class Component
{
	/// <summary>
	/// Check all of our properties for a [RequireComponent] attribute. 
	/// If we find one, and the property is null, try to find one or create one.
	/// Runs in the editor as well as in game.
	/// </summary>
	void CheckRequireComponent()
	{
		// A destroyed GameObject finds none of its components, so creating them here can recurse forever
		if ( GameObject.IsDestroyed ) return;

		foreach ( var prop in ReflectionQueryCache.RequiredComponentMembers( GetType() ) )
		{
			if ( prop.PropertyType.IsAssignableTo( typeof( Component ) ) )
			{
				GetOrCreateRequiredComponent( prop );
			}
		}
	}

	private void GetOrCreateRequiredComponent( PropertyDescription prop )
	{
		var val = prop.GetValue( this );
		if ( val is not null ) return;

		var c = Components.Get( prop.PropertyType, FindMode.EverythingInSelf );
		if ( c is not null )
		{
			prop.SetValue( this, c );
			return;
		}

		// Missing, so create it
		{
			var typeDesc = GlobalContext.Current.TypeLibrary.GetType( prop.PropertyType );
			prop.SetValue( this, Components.Create( typeDesc ) );
		}
	}
}
