namespace Sandbox;

/// <summary>
/// An engine <see cref="Vector3"/> sync var that's only needed roughly, sent as half floats: velocities others only
/// look at or start from when they take over.
/// </summary>
[AttributeUsage( AttributeTargets.Property )]
internal sealed class QuantizedSyncAttribute : Attribute
{
}
