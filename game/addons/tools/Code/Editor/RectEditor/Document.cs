using Editor.MeshEditor;
using System.Text.Json.Serialization;

namespace Editor.RectEditor;

public enum SelectionOperation
{
	None,
	Set,
	Add,
	Remove,
};

public partial class Document
{
	public class Rectangle
	{
		[WideMode, ShowIf( nameof( UseNormalizedValues ), true )]
		public Vector2 Min { get; set; }

		[WideMode, ShowIf( nameof( UseNormalizedValues ), true )]
		public Vector2 Max { get; set; }

		[JsonIgnore, Step( 1 )]
		[WideMode, ShowIf( nameof( UseNormalizedValues ), false )]
		public Vector2 Position
		{
			get => Min * Session.GetImageSize();
			set
			{
				var lastMin = Min;
				Min = value / Session.GetImageSize();
				Max += (Min - lastMin);
			}
		}

		[JsonIgnore, Step( 1 )]
		[WideMode, ShowIf( nameof( UseNormalizedValues ), false )]
		public Vector2 Size
		{
			get => (Max - Min) * Session.GetImageSize();
			set
			{
				Max = Min + value / Session.GetImageSize();
			}
		}

		public bool AllowRotation { get; set; }
		public bool AllowTiling { get; set; }
		[WideMode] public Color Color { get; set; }

		[Hide, JsonIgnore]
		public virtual bool CanDelete => true;

		[Hide] internal int SetIndex { get; init; }

		[Hide, JsonIgnore] protected Window Session;
		[Hide, JsonIgnore] protected bool UseNormalizedValues => Session?.Settings?.ShowNormalizedValues ?? false;

		public bool IsPointInRectangle( Vector2 point )
		{
			return (point.x >= Min.x) && (point.x <= Max.x) &&
				(point.y >= Min.y) && (point.y <= Max.y);
		}

		public float DistanceFromPointToCenter( Vector2 point )
		{
			return point.Distance( (Min + Max) * 0.5f );
		}

		public virtual void OnPaint( RectView view, Painter painter )
		{

		}

		public Rectangle( Window window )
		{
			Session = window;
		}
	};

	public List<Rectangle> Rectangles { get; set; } = new();
	public List<Rectangle> SelectedRectangles { get; set; } = new();

	int revision, savedRevision, nextRevision;
	public bool Modified
	{
		get => revision != savedRevision;
		set
		{
			if ( value ) revision = ++nextRevision;
			else savedRevision = revision;
		}
	}

	[JsonIgnore]
	public Action OnModified { get; set; }

	// Keep the live rectangles (and their window and mesh references) across undo.
	internal Action Capture( Settings settings )
	{
		var values = Rectangles.Select( r => (r, r.Min, r.Max, r.AllowRotation, r.AllowTiling, r.Color) ).ToArray();
		var selection = SelectedRectangles.ToArray();
		var mesh = settings.IsFastTextureTool ? Rectangles.OfType<MeshRectangle>().FirstOrDefault() : null;
		var vertices = mesh?.UnwrappedVertexPositions.ToArray();
		var capturedRevision = revision;
		var gridSize = settings.GridSize;
		return () =>
		{
			Rectangles.Clear();
			foreach ( var (rect, min, max, rotate, tile, color) in values )
			{
				rect.Min = min;
				rect.Max = max;
				rect.AllowRotation = rotate;
				rect.AllowTiling = tile;
				rect.Color = color;
				Rectangles.Add( rect );
			}

			if ( mesh != null ) mesh.UnwrappedVertexPositions = [.. vertices];
			SelectedRectangles = [.. selection];
			revision = capturedRevision;
			settings.GridSize = gridSize;
			OnModified?.Invoke();
		};
	}

	public Document()
	{
	}

	internal string[] SetNames { get; } = [""];
	internal int SkippedRectangles { get; }

	public Document( Window session, RectAssetData data, Action onModified )
	{
		OnModified = onModified;
		if ( data.RectangleSets is not { Count: > 0 } sets ) return;

		SetNames = sets.Select( set => set?.Name ).ToArray();
		for ( int i = 0; i < sets.Count; i++ )
		{
			foreach ( var rectangle in sets[i]?.Rectangles ?? [] )
			{
				if ( rectangle?.IsValid != true )
				{
					SkippedRectangles++;
					continue;
				}

				Rectangles.Add( new Rectangle( session )
				{
					SetIndex = i,
					Min = rectangle.Lower,
					Max = rectangle.Upper,
					AllowRotation = rectangle.Properties?.AllowRotation ?? false,
					AllowTiling = rectangle.Properties?.AllowTiling ?? false,
					Color = RandomColor()
				} );
			}
		}
	}

	public Rectangle AddRectangle( Window session, Rect rect )
	{
		var rectangle = new Rectangle( session )
		{
			Min = rect.TopLeft,
			Max = rect.BottomRight,
			Color = RandomColor()
		};

		Rectangles.Add( rectangle );

		SetModified();

		return rectangle;
	}

	public MeshRectangle AddMeshRectangle( Window session, MeshFace[] meshFaces, FastTextureSettings settings = default )
	{
		var meshRectangle = new MeshRectangle( session, meshFaces )
		{
			Color = RandomColor()
		};

		meshRectangle.ApplyMapping( settings, resetBoundsFromUseExisting: false );

		if ( meshRectangle.Min == Vector2.Zero && meshRectangle.Max == Vector2.Zero )
		{
			var tempSettings = new FastTextureSettings { Mapping = MappingMode.UseExisting };
			meshRectangle.ApplyMapping( tempSettings, resetBoundsFromUseExisting: false );
			if ( settings.Mapping != MappingMode.UseExisting )
			{
				meshRectangle.ApplyMapping( settings, resetBoundsFromUseExisting: true );
			}
		}

		Rectangles.Add( meshRectangle );
		SetModified();

		return meshRectangle;
	}

	public void DeleteRectangles( IEnumerable<Rectangle> rectangles )
	{
		foreach ( var rectangle in rectangles )
		{
			if ( !rectangle.CanDelete )
				continue;

			SelectedRectangles.Remove( rectangle );
			Rectangles.Remove( rectangle );
		}

		SetModified();
	}

	public void ClearSelection()
	{
		SelectedRectangles.Clear();

		OnModified?.Invoke();
	}

	public void SelectAll()
	{
		SelectedRectangles = Rectangles.ToList();

		OnModified?.Invoke();
	}

	public void SelectRectangle( Rectangle rectangle, SelectionOperation op )
	{
		if ( op == SelectionOperation.Set )
		{
			SelectedRectangles.Clear();

			if ( rectangle is null )
			{
				op = SelectionOperation.None;
			}
			else
			{
				op = SelectionOperation.Add;
			}
		}

		if ( op == SelectionOperation.Add && rectangle is not null && !SelectedRectangles.Contains( rectangle ) )
		{
			SelectedRectangles.Add( rectangle );
		}
		else if ( op == SelectionOperation.Remove )
		{
			SelectedRectangles.Remove( rectangle );
		}

		OnModified?.Invoke();
	}

	public bool IsRectangleSelected( Rectangle rectangle )
	{
		return SelectedRectangles.Contains( rectangle );
	}

	private void SetModified()
	{
		Modified = true;
		OnModified?.Invoke();
	}

	private static Color RandomColor()
	{
		const int rangeMin = 32;
		const int rangeMax = 128;

		var r = (byte)Game.Random.Int( rangeMin, rangeMax );
		var g = (byte)Game.Random.Int( rangeMin, rangeMax );
		var b = (byte)Game.Random.Int( rangeMin, rangeMax );
		return new Color32( r, g, b ).ToColor();
	}
}
