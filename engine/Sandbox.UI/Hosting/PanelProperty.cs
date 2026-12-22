using System.Reflection;

namespace Sandbox.UI;

/// <summary>Named UI properties don't require the game/editor's complete member catalog.</summary>
internal readonly struct PanelProperty
{
	readonly PropertyInfo property;
	readonly PropertyDescription description;

	PanelProperty( PropertyInfo property, PropertyDescription description )
	{
		this.property = property;
		this.description = description;
	}

	internal bool IsValid => UIContext.DynamicTypeLibrary ? description is not null : property is not null;
	internal bool CanWrite => UIContext.DynamicTypeLibrary ? description?.CanWrite ?? false : property?.CanWrite ?? false;
	internal Type PropertyType => UIContext.DynamicTypeLibrary ? description?.PropertyType : property?.PropertyType;

	internal static PanelProperty Find( Panel panel, string name )
	{
		if ( string.IsNullOrEmpty( name ) ) return default;
		if ( UIContext.DynamicTypeLibrary )
			return new( null, UIContext.Current.TypeLibrary?.GetType( panel.GetType() )?.GetProperty( name ) );

		// GetProperty throws for hidden properties with different types. Match the member catalog's
		// first instance property instead, and never treat an indexer as a named UI parameter.
		var property = panel.GetType().GetProperties( BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic )
			.FirstOrDefault( p => string.Equals( p.Name, name, StringComparison.OrdinalIgnoreCase ) && p.GetIndexParameters().Length == 0 );
		return new( property, null );
	}

	internal object GetValue( object target ) => UIContext.DynamicTypeLibrary ? description.GetValue( target ) : property.GetValue( target );
	internal void SetValue( object target, object value )
	{
		if ( UIContext.DynamicTypeLibrary ) description.SetValue( target, value );
		else property.SetValue( target, value );
	}
}
