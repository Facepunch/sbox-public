using System;

namespace Editor
{
	[AttributeUsage( AttributeTargets.Class )]
	public class EditorAppAttribute : Attribute, Sandbox.ITypeAttribute
	{
		public string Title { get; set; }
		public string Icon { get; set; }
		public string Description { get; set; }
		public Type TargetType { get; set; }


		public EditorAppAttribute( string title, string icon, string description )
		{
			Title = title;
			Icon = icon;
			Description = description;
		}

		/// <summary>
		/// Shows a new window of a <see cref="Widget"/> app, or calls a panel app's public static parameterless <c>Open</c>.
		/// </summary>
		public void Open()
		{
			if ( !TargetType.IsAssignableTo( typeof( Widget ) ) )
			{
				EditorTypeLibrary.GetType( TargetType )?.GetStaticMethod( "Open" )?.Invoke( null );
				return;
			}

			var window = EditorTypeLibrary.Create<Widget>( TargetType );
			window.Show();
		}
	}
}
