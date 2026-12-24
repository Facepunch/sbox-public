namespace Sandbox;

internal static class PanelSpace
{
	internal const float ScreenToWorldScale = 0.05f;
	internal static Matrix ToObject() => Matrix.CreateRotation( Rotation.From( 0, 90, 90 ) ) * Matrix.CreateScale( ScreenToWorldScale );
}
