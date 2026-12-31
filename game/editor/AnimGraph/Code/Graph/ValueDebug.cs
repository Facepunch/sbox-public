using Sandbox.Animation;

namespace Editor.AnimGraph;

public readonly record struct ValueDebugInfo(
	GraphDebug.NodeValue Value,
	string IdName,
	string TargetBoneName );

public static class ValueDebug
{
	private static readonly Color TrueColor = new( 50.0f / 255.0f, 205.0f / 255.0f, 50.0f / 255.0f );
	private static readonly Color FalseColor = Color.Parse( "#cd5c5c" ) ?? default;

	public static bool IsSupported( GraphValueKind type ) => type is
		GraphValueKind.Bool
		or GraphValueKind.Id
		or GraphValueKind.Float
		or GraphValueKind.Vector
		or GraphValueKind.Target;

	/// <summary>
	/// Number of text lines a value readout of this type occupies. Targets can show a
	/// transform over three lines; everything else is a single line.
	/// </summary>
	public static int LineCount( GraphValueKind type ) =>
		type == GraphValueKind.Target ? 3 : 1;

	/// <summary>
	/// A compact single-line form of the live value for showing inline (e.g. on an output
	/// pin), or null for types/values with no concise form.
	/// </summary>
	public static string ShortValue( GraphValueKind type, ValueDebugInfo info ) => type switch
	{
		GraphValueKind.Bool => info.Value.Bool ? "True" : "False",
		GraphValueKind.Id => string.IsNullOrEmpty( info.IdName ) ? null : info.IdName,
		GraphValueKind.Float => $"{info.Value.Float:0.###}",
		GraphValueKind.Vector => $"{info.Value.Vector.x:0.##}, {info.Value.Vector.y:0.##}, {info.Value.Vector.z:0.##}",
		_ => null,
	};

	/// <summary>
	/// One line of the value readout, or an "N/A" placeholder when not live.
	/// </summary>
	public static (string Text, Color Color) Line( int index, GraphValueKind type, bool hasValue, ValueDebugInfo info )
	{
		if ( !hasValue )
			return (index == 0 ? "Value: N/A" : "", Color.White);

		return type switch
		{
			GraphValueKind.Bool =>
				($"Value: {(info.Value.Bool ? "True" : "False")}", info.Value.Bool ? TrueColor : FalseColor),
			GraphValueKind.Id => ($"Value: {info.IdName}", Color.White),
			GraphValueKind.Float => ($"Value: {info.Value.Float:0.000}", Color.White),
			GraphValueKind.Vector =>
				($"X: {info.Value.Vector.x:0.00}, Y: {info.Value.Vector.y:0.00}, Z: {info.Value.Vector.z:0.00}", Color.White),
			GraphValueKind.Target => (TargetLine( index, info ), Color.White),
			_ => ("", Color.White),
		};
	}

	private static string TargetLine( int index, ValueDebugInfo info )
	{
		if ( !info.Value.IsTargetSet )
			return index == 0 ? "Not Set" : "";

		if ( info.Value.IsBoneTarget )
			return index == 0 ? $"Value: {info.TargetBoneName}" : "";

		var transform = info.Value.TargetTransform;
		var angles = transform.Rotation.Angles();

		return index switch
		{
			0 => $"Rot: X: {angles.pitch:0.000}, Y: {angles.yaw:0.000}, Z: {angles.roll:0.000}",
			1 => $"Trans: X: {transform.Position.x:0.000}, Y: {transform.Position.y:0.000}, Z: {transform.Position.z:0.000}",
			_ => $"Scl: {transform.UniformScale:0.000}",
		};
	}

	/// <summary>Height of one text readout line.</summary>
	public const float LineHeight = 20.0f;

	internal static void BuildReadout( Sandbox.UI.Panel parent, Node node )
	{
		var lines = LineCount( node.OutputKind );
		parent.AddChild( new DebugPreview( lines * LineHeight, ( painter, rect ) =>
		{
			for ( var i = 0; i < lines; i++ )
			{
				var (text, color) = Line( i, node.OutputKind, node.HasLiveDebugValue, node.LiveDebugValue );
				painter.TextStyle = new() { FontSize = 12, Color = color, Alignment = TextFlag.LeftCenter };
				painter.Text( text, new Rect( rect.Left, rect.Top + LineHeight * i, rect.Width, LineHeight ) );
			}
		} ) );
	}
}
