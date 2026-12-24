using Breen;

namespace Sandbox;

/// <summary>
/// A script setter resumes its borrowed call frame. Native writes pass the default value
/// and use the original delegates. Both paths borrow the property, including its value.
/// </summary>
internal readonly ref struct ScriptPropertyWrite<T>( ScriptMethodCall frame, Func<object, T> getter )
{
	private readonly ScriptMethodCall call = frame;

	internal T Read( in WrappedPropertySet<T> property ) => call.IsValid ? getter( call.Instance ) : property.Getter();

	internal void Apply( in WrappedPropertySet<T> property )
	{
		if ( call.IsValid )
		{
			call.InvokeOriginal();
		}
		else
		{
			property.Setter?.Invoke( property.Value );
		}
	}
}
