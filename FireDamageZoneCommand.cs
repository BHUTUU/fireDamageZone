using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using System;
using System.Collections.Generic;
using AcadApplication = Autodesk.AutoCAD.ApplicationServices.Application;
using AcadColor = Autodesk.AutoCAD.Colors.Color;
using AcadDocument = Autodesk.AutoCAD.ApplicationServices.Document;
using AcadOpenMode = Autodesk.AutoCAD.DatabaseServices.OpenMode;
using AcadRegion = Autodesk.AutoCAD.DatabaseServices.Region;
using AcadTransaction = Autodesk.AutoCAD.DatabaseServices.Transaction;
namespace FireDamageZone
{
    public class FireDamageZoneCommand
    {
        private const string LayerName = "FireDamageZone";
        private const double Tolerance = 1e-12;
        private static double FireDamageZoneFormula(double x)
        {
            return 0.6977 * x + 0.9144;
        }
        private struct V2
        {
            public double X;
            public double Y;
            public V2(double x, double y)
            {
                X = x;
                Y = y;
            }
            public static V2 operator +(V2 a, V2 b)
            {
                return new V2(a.X + b.X, a.Y + b.Y);
            }
            public static V2 operator -(V2 a, V2 b)
            {
                return new V2(a.X - b.X, a.Y - b.Y);
            }
            public static V2 operator *(V2 a, double s)
            {
                return new V2(a.X * s, a.Y * s);
            }
            public double Length
            {
                get { return Math.Sqrt(X * X + Y * Y); }
            }
            public V2 Normalize()
            {
                double length = Length;
                if (length == 0)
                    return new V2(0, 0);
                return new V2(X / length, Y / length);
            }
            public static double Cross(V2 a, V2 b)
            {
                return a.X * b.Y - a.Y * b.X;
            }
            public static double Dot(V2 a, V2 b)
            {
                return a.X * b.X + a.Y * b.Y;
            }
            public Point2d ToPoint2d()
            {
                return new Point2d(X, Y);
            }
        }
        private struct FilletVertex
        {
            public V2 Point;
            public double Bulge;
            public FilletVertex(V2 point, double bulge)
            {
                Point = point;
                Bulge = bulge;
            }
        }
        [CommandMethod("FIREDAMAGEZONE")]
        public void FireDamageZone()
        {
            AcadDocument doc = AcadApplication.DocumentManager.MdiActiveDocument;
            Database db = doc.Database;
            Editor ed = doc.Editor;
            try
            {
                TypedValue[] filterValues = { new TypedValue((int)DxfCode.Start, "LWPOLYLINE,POLYLINE") };
                SelectionFilter filter = new SelectionFilter(filterValues);
                PromptSelectionOptions selectionOptions = new PromptSelectionOptions();
                selectionOptions.MessageForAdding = "\nSelect closed rectangular polylines: ";
                PromptSelectionResult selectionResult = ed.GetSelection(selectionOptions, filter);
                if (selectionResult.Status != PromptStatus.OK)
                {
                    ed.WriteMessage("\nNo selection - exiting.");
                    return;
                }
                ObjectId[] selectedIds = selectionResult.Value.GetObjectIds();
                List<List<V2>> rectangles = new List<List<V2>>();
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    foreach (ObjectId id in selectedIds)
                    {
                        Entity entity = tr.GetObject(id, OpenMode.ForRead) as Entity;
                        List<V2> points = GetPolylinePoints(entity, tr);
                        if (points == null || points.Count != 4 || !IsValidRectangle(points))
                        {
                            ed.WriteMessage("\nOne of the selected polylines is not a valid closed rectangle.");
                            return;
                        }
                        rectangles.Add(points);
                    }
                    tr.Commit();
                }
                if (rectangles.Count == 0)
                {
                    ed.WriteMessage("\nNo valid rectangles found.");
                    return;
                }
                List<List<double>> wallLengths = new List<List<double>>();
                List<List<double>> fireWallOffsets = new List<List<double>>();
                foreach (List<V2> rectangle in rectangles)
                {
                    List<V2> points = EnsureCounterClockwise(rectangle);
                    List<double> lengths = new List<double>();
                    List<double> offsets = new List<double>();
                    for (int i = 0; i < 4; i++)
                    {
                        V2 start = points[i];
                        V2 end = points[(i + 1) % 4];
                        double length = (end - start).Length;
                        lengths.Add(length);
                        offsets.Add(FireDamageZoneFormula(length));
                    }
                    wallLengths.Add(lengths);
                    fireWallOffsets.Add(offsets);
                }
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    LayerTable layerTable = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    ObjectId layerId;
                    if (!layerTable.Has(LayerName))
                    {
                        layerTable.UpgradeOpen();
                        LayerTableRecord layerRecord = new LayerTableRecord();
                        layerRecord.Name = LayerName;
                        layerId = layerTable.Add(layerRecord);
                        tr.AddNewlyCreatedDBObject(layerRecord, true);
                    }
                    else
                    {
                        layerId = layerTable[LayerName];
                    }
                    List<Polyline> createdPolylines = new List<Polyline>();
                    for (int i = 0; i < rectangles.Count; i++)
                    {
                        List<V2> points = EnsureCounterClockwise(rectangles[i]);
                        List<double> offsets = fireWallOffsets[i];
                        double radius;
                        List<FilletVertex> filletedPoints = FilletedOffsetPolyline(points, offsets, out radius);
                        Polyline polyline = DrawLightweightPolyline(filletedPoints, layerId);
                        createdPolylines.Add(polyline);
                        ed.WriteMessage("\nRect {0}: Offsets=[{1}], Exact Fillet Radius={2}", i, string.Join(", ", offsets), radius);
                    }
                    ed.WriteMessage("\nMerging boundaries via AutoCAD Region objects...");
                    List<Region> regions = new List<Region>();
                    foreach (Polyline polyline in createdPolylines)
                    {
                        try
                        {
                            DBObjectCollection curveCollection = new DBObjectCollection();
                            curveCollection.Add(polyline);
                            DBObjectCollection regionCollection = Region.CreateFromCurves(curveCollection);
                            foreach (DBObject obj in regionCollection)
                            {
                                Region region = obj as Region;
                                if (region != null)
                                {
                                    regions.Add(region);
                                }
                            }
                        }
                        catch (System.Exception ex)
                        {
                            ed.WriteMessage("\nFailed to convert polyline to region: {0}", ex.Message);
                        }
                        finally
                        {
                            polyline.Dispose();
                        }
                    }
                    if (regions.Count > 0)
                    {
                        Region masterRegion = regions[0];
                        for (int i = 1; i < regions.Count; i++)
                        {
                            try
                            {
                                masterRegion.BooleanOperation(BooleanOperationType.BoolUnite, regions[i]);
                            }
                            catch (System.Exception ex)
                            {
                                ed.WriteMessage("\nBoolean union failed: {0}", ex.Message);
                            }
                            finally
                            {
                                regions[i].Dispose();
                            }
                        }
                        ed.WriteMessage("\nSuccessfully merged all regions.");
                        DBObjectCollection exploded = new DBObjectCollection();
                        masterRegion.Explode(exploded);
                        BlockTable blockTable = (BlockTable)tr.GetObject(db.BlockTableId, AcadOpenMode.ForRead);
                        BlockTableRecord modelSpace = (BlockTableRecord)tr.GetObject(blockTable[BlockTableRecord.ModelSpace], AcadOpenMode.ForWrite);
                        try
                        {
                            List<Polyline> joinedPolylines = JoinExplodedEntities(exploded, 1e-6);
                            foreach (Polyline polyline in joinedPolylines)
                            {
                                polyline.Layer = LayerName;
                                polyline.Color = AcadColor.FromColorIndex(ColorMethod.ByAci, 1);
                                modelSpace.AppendEntity(polyline);
                                tr.AddNewlyCreatedDBObject(polyline, true);
                            }
                            ed.WriteMessage("\nSuccessfully joined {0} polyline boundaries.", joinedPolylines.Count);
                        }
                        finally
                        {
                            foreach (DBObject obj in exploded)
                            {
                                obj.Dispose();
                            }
                            masterRegion.Dispose();
                        }
                    }
                    else
                    {
                        ed.WriteMessage("\nCould not convert polylines to regions for merging.");
                    }
                    tr.Commit();
                }
                ed.Regen();
                ed.WriteMessage("\nDone! Check AutoCAD.");
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage("\nError: {0}", ex.Message);
            }
        }
        private static List<V2> GetPolylinePoints(Entity entity, Transaction tr)
        {
            List<V2> points = new List<V2>();
            if (entity == null)
                return null;
            if (entity is Polyline polyline)
            {
                if (!polyline.Closed)
                    return null;
                for (int i = 0; i < polyline.NumberOfVertices; i++)
                {
                    Point2d point = polyline.GetPoint2dAt(i);
                    points.Add(new V2(point.X, point.Y));
                }
            }
            else if (entity is Polyline2d polyline2d)
            {
                if (!polyline2d.Closed)
                    return null;
                foreach (ObjectId vertexId in polyline2d)
                {
                    Vertex2d vertex = tr.GetObject(vertexId, OpenMode.ForRead) as Vertex2d;
                    if (vertex != null)
                    {
                        Point3d position = vertex.Position;
                        points.Add(new V2(position.X, position.Y));
                    }
                }
            }
            else
            {
                return null;
            }
            return points;
        }
        private struct JoinedSegment
        {
            public Point3d Start;
            public Point3d End;
            public double Bulge;
            public JoinedSegment(Point3d start, Point3d end, double bulge)
            {
                Start = start;
                End = end;
                Bulge = bulge;
            }
        }
        private static List<Polyline> JoinExplodedEntities(DBObjectCollection exploded, double tolerance)
        {
            List<JoinedSegment> segments = new List<JoinedSegment>();
            foreach (DBObject obj in exploded)
            {
                Curve curve = obj as Curve;
                if (curve == null)
                    continue;
                if (!(curve is Line) && !(curve is Arc))
                    continue;
                double bulge = 0.0;
                if (curve is Arc arc)
                {
                    double sweep = arc.EndAngle - arc.StartAngle;
                    while (sweep <= 0) sweep += Math.PI * 2.0;
                    double direction = arc.Normal.Z >= 0 ? 1.0 : -1.0;
                    bulge = Math.Tan(sweep / 4.0) * direction;
                }
                segments.Add(new JoinedSegment(curve.StartPoint, curve.EndPoint, bulge));
            }
            List<Polyline> result = new List<Polyline>();
            bool[] used = new bool[segments.Count];
            for (int i = 0; i < segments.Count; i++)
            {
                if (used[i])
                    continue;
                List<JoinedSegment> chain = new List<JoinedSegment>();
                JoinedSegment first = segments[i];
                chain.Add(first);
                used[i] = true;
                Point3d startPoint = first.Start;
                Point3d currentPoint = first.End;
                bool closed = false;
                while (chain.Count <= segments.Count)
                {
                    if (currentPoint.DistanceTo(startPoint) <= tolerance)
                    {
                        closed = true;
                        break;
                    }
                    int nextIndex = -1;
                    bool reversed = false;
                    for (int j = 0; j < segments.Count; j++)
                    {
                        if (used[j])
                            continue;
                        if (segments[j].Start.DistanceTo(currentPoint) <= tolerance)
                        {
                            nextIndex = j;
                            reversed = false;
                            break;
                        }
                        if (segments[j].End.DistanceTo(currentPoint) <= tolerance)
                        {
                            nextIndex = j;
                            reversed = true;
                            break;
                        }
                    }
                    if (nextIndex < 0)
                        break;
                    JoinedSegment next = segments[nextIndex];
                    if (reversed)
                    {
                        next = new JoinedSegment(next.End, next.Start, -next.Bulge);
                    }
                    chain.Add(next);
                    used[nextIndex] = true;
                    currentPoint = next.End;
                }
                if (chain.Count == 0)
                    continue;
                Polyline polyline = new Polyline();
                for (int j = 0; j < chain.Count; j++)
                {
                    JoinedSegment segment = chain[j];
                    polyline.AddVertexAt(j, new Point2d(segment.Start.X, segment.Start.Y), segment.Bulge, 0.0, 0.0);
                }
                if (!closed)
                {
                    polyline.AddVertexAt(chain.Count, new Point2d(currentPoint.X, currentPoint.Y), 0.0, 0.0, 0.0);
                }
                polyline.Closed = closed;
                result.Add(polyline);
            }
            return result;
        }
        private static bool IsValidRectangle(List<V2> points)
        {
            if (points == null || points.Count != 4)
                return false;
            double area = SignedArea(points);
            if (Math.Abs(area) < Tolerance)
                return false;
            for (int i = 0; i < 4; i++)
            {
                V2 current = points[i];
                V2 next = points[(i + 1) % 4];
                if ((next - current).Length < Tolerance)
                    return false;
            }
            return true;
        }
        private static double SignedArea(List<V2> points)
        {
            double area = 0.0;
            for (int i = 0; i < points.Count; i++)
            {
                V2 current = points[i];
                V2 next = points[(i + 1) % points.Count];
                area += current.X * next.Y - next.X * current.Y;
            }
            return area / 2.0;
        }
        private static List<V2> EnsureCounterClockwise(List<V2> points)
        {
            List<V2> result = new List<V2>(points);
            if (SignedArea(result) < 0)
            {
                result.Reverse();
            }
            return result;
        }
        private static V2 LineIntersect(V2 p1, V2 d1, V2 p2, V2 d2)
        {
            double denominator = V2.Cross(d1, d2);
            if (Math.Abs(denominator) < Tolerance)
                return new V2(double.NaN, double.NaN);
            double t = V2.Cross(p2 - p1, d2) / denominator;
            return p1 + d1 * t;
        }
        private static Tuple<V2, V2> SignedOffsetLine(V2 point, V2 direction, double offset)
        {
            V2 normal = new V2(direction.Y, -direction.X);
            return Tuple.Create(point + normal * offset, direction);
        }
        private static List<FilletVertex> FilletedOffsetPolyline(List<V2> rectangleCoordinates, List<double> offsets, out double radius)
        {
            List<V2> points = new List<V2>(rectangleCoordinates);
            V2[] directions = new V2[4];
            for (int i = 0; i < 4; i++)
            {
                directions[i] = (points[(i + 1) % 4] - points[i]).Normalize();
            }
            Tuple<V2, V2>[] offsetLines = new Tuple<V2, V2>[4];
            for (int i = 0; i < 4; i++)
            {
                offsetLines[i] = SignedOffsetLine(points[i], directions[i], offsets[i]);
            }
            List<V2> corners = new List<V2>();
            for (int i = 0; i < 4; i++)
            {
                Tuple<V2, V2> previous = offsetLines[(i - 1 + 4) % 4];
                Tuple<V2, V2> current = offsetLines[i];
                V2 corner = LineIntersect(previous.Item1, previous.Item2, current.Item1, current.Item2);
                if (double.IsNaN(corner.X))
                {
                    V2 normal = new V2(directions[(i - 1 + 4) % 4].Y, -directions[(i - 1 + 4) % 4].X);
                    corner = points[i] + normal * offsets[(i - 1 + 4) % 4];
                }
                corners.Add(corner);
            }
            radius = double.PositiveInfinity;
            foreach (double offset in offsets)
            {
                radius = Math.Min(radius, offset);
            }
            if (radius <= 1e-9)
            {
                List<FilletVertex> output = new List<FilletVertex>();
                foreach (V2 corner in corners)
                {
                    output.Add(new FilletVertex(corner, 0.0));
                }
                return output;
            }
            List<FilletVertex> result = new List<FilletVertex>();
            for (int i = 0; i < 4; i++)
            {
                V2 vertex = corners[i];
                V2 previous = corners[(i - 1 + 4) % 4];
                V2 next = corners[(i + 1) % 4];
                V2 vIn = (previous - vertex).Normalize();
                V2 vOut = (next - vertex).Normalize();
                double dot = V2.Dot(vIn, vOut);
                dot = Math.Max(-1.0, Math.Min(1.0, dot));
                double angle = Math.Acos(dot);
                double tangentDistance = radius / Math.Tan(angle / 2.0);
                V2 tangentIn = vertex + vIn * tangentDistance;
                V2 tangentOut = vertex + vOut * tangentDistance;
                double centerDistance = radius / Math.Sin(angle / 2.0);
                V2 bisector = (vIn + vOut).Normalize();
                V2 center = vertex + bisector * centerDistance;
                double angle1 = Math.Atan2(tangentIn.Y - center.Y, tangentIn.X - center.X);
                double angle2 = Math.Atan2(tangentOut.Y - center.Y, tangentOut.X - center.X);
                double sweep = (angle2 - angle1) % (2.0 * Math.PI);
                if (sweep < 0)
                    sweep += 2.0 * Math.PI;
                if (sweep > Math.PI)
                    sweep -= 2.0 * Math.PI;
                double bulge = Math.Tan(sweep / 4.0);
                result.Add(new FilletVertex(tangentIn, bulge));
                result.Add(new FilletVertex(tangentOut, 0.0));
            }
            return result;
        }
        private static Polyline DrawLightweightPolyline(List<FilletVertex> vertices, ObjectId layerId)
        {
            Polyline polyline = new Polyline();
            for (int i = 0; i < vertices.Count; i++)
            {
                polyline.AddVertexAt(i, vertices[i].Point.ToPoint2d(), vertices[i].Bulge, 0.0, 0.0);
            }
            polyline.Closed = true;
            polyline.LayerId = layerId;
            return polyline;
        }
    }
}