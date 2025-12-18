using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.ApplicationServices;

namespace ImportColumnsFromACAD
{
    [Transaction(TransactionMode.Manual)]
    [Autodesk.Revit.DB.Macros.AddInId("AA6192AA-5297-40AF-A3AC-9CA3477EB935")]
    public partial class ThisApplication
    {
        // 定義柱資料結構
        public class ColumnData
        {
            public XYZ Center { get; set; }
            public double Width { get; set; }  // B (短邊)
            public double Height { get; set; } // H (長邊)
            public double Rotation { get; set; } // 旋轉角度 (弧度)
        }

        // 定義牆資料結構
        public class WallData
        {
            public XYZ StartPoint { get; set; }
            public XYZ EndPoint { get; set; }
            public double Thickness { get; set; }
        }

        private void Module_Startup(object sender, EventArgs e)
        {
            // Revit 2024 Macro VSTA 自動建立
        }

        private void Module_Shutdown(object sender, EventArgs e)
        {
        }
        
        public void ImportColumnsFromCAD()
        {
            UIDocument uiDoc = this.ActiveUIDocument;
            Document doc = uiDoc.Document;

            // 1. 取得所有已連結的 CAD 檔案
            List<ImportInstance> cadLinks = new FilteredElementCollector(doc)
                .OfClass(typeof(ImportInstance))
                .Cast<ImportInstance>()
                .Where(i => i.IsLinked)
                .ToList();

            if (cadLinks.Count == 0)
            {
                TaskDialog.Show("Error", "No CAD links found in this project.\nPlease link a CAD file first.");
                return;
            }

            // 2. 讓使用者選擇要處理的 CAD Link
            ImportInstance selectedCadLink = SelectCADLink(cadLinks);
            if (selectedCadLink == null)
            {
                return;
            }

            // 3. 從選擇的 CAD Link 取得幾何資訊
            List<ColumnData> columnDataList = new List<ColumnData>();
            List<WallData> wallDataList = new List<WallData>();

            GeometryElement geoElem = selectedCadLink.get_Geometry(new Options());
            if (geoElem == null)
            {
                TaskDialog.Show("Error", "Cannot get geometry from CAD link.");
                return;
            }

            // 4. 遍歷 CAD 幾何
            foreach (GeometryObject geoObj in geoElem)
            {
                GeometryInstance geoInst = geoObj as GeometryInstance;
                if (geoInst == null) continue;

                GeometryElement instGeom = geoInst.GetInstanceGeometry();
                if (instGeom == null) continue;

                // 收集所有線條，依圖層分類
                List<Curve> colLines = new List<Curve>();
                List<Curve> wallLines = new List<Curve>();

                foreach (GeometryObject instObj in instGeom)
                {
                    GraphicsStyle gs = null;
                    string layerName = "";

                    // 處理 PolyLine (柱)
                    PolyLine polyLine = instObj as PolyLine;
                    if (polyLine != null)
                    {
                        gs = doc.GetElement(polyLine.GraphicsStyleId) as GraphicsStyle;
                        if (gs != null)
                        {
                            layerName = gs.GraphicsStyleCategory.Name.Trim();
                            if (layerName == "-COL")
                            {
                                IList<XYZ> points = polyLine.GetCoordinates();
                                if (points.Count == 5) // 封閉的 4 點多段線
                                {
                                    ColumnData colData = AnalyzePolylineFromRevit(points);
                                    if (colData != null)
                                        columnDataList.Add(colData);
                                }
                            }
                        }
                    }

                    // 處理 Line (牆)
                    Line line = instObj as Line;
                    if (line != null)
                    {
                        gs = doc.GetElement(line.GraphicsStyleId) as GraphicsStyle;
                        if (gs != null)
                        {
                            layerName = gs.GraphicsStyleCategory.Name.Trim();
                            if (layerName == "-WALL")
                            {
                                wallLines.Add(line);
                            }
                        }
                    }
                }

                // 分析牆線配對
                wallDataList.AddRange(AnalyzeWallLines(wallLines));
            }

            // 5. 選擇 Level
            Level level = new FilteredElementCollector(doc)
                             .OfClass(typeof(Level))
                             .FirstElement() as Level;
            if (level == null)
            {
                TaskDialog.Show("Error", "No Level found in this document.");
                return;
            }

            int createdColumns = 0;
            int createdWalls = 0;

            using (Transaction tx = new Transaction(doc, "Create Columns and Walls from CAD"))
            {
                tx.Start();

                // 6. 建立柱
                foreach (var colData in columnDataList)
                {
                    try
                    {
                        FamilySymbol colType = GetOrCreateColumnType(doc, colData.Width, colData.Height);
                        
                        if (colType == null) continue;

                        if (!colType.IsActive)
                            colType.Activate();

                        XYZ insertPt = new XYZ(colData.Center.X, colData.Center.Y, level.Elevation);
                        
                        FamilyInstance column = doc.Create.NewFamilyInstance(insertPt, colType, level, StructuralType.Column);
                        
                        if (Math.Abs(colData.Rotation) > 0.001)
                        {
                            Line axis = Line.CreateBound(insertPt, insertPt + XYZ.BasisZ);
                            ElementTransformUtils.RotateElement(doc, column.Id, axis, colData.Rotation);
                        }
                        
                        createdColumns++;
                    }
                    catch (Exception ex)
                    {
                        // 繼續處理其他柱子
                    }
                }

                // 7. 建立牆
                foreach (var wallData in wallDataList)
                {
                    try
                    {
                        WallType wallType = GetOrCreateWallType(doc, wallData.Thickness);
                        
                        if (wallType == null)
                        {
                            TaskDialog.Show("Warning", "Cannot find or create wall type.");
                            continue;
                        }

                        // 建立牆的基準線 (使用原始座標，不加 level.Elevation)
                        XYZ start = wallData.StartPoint;
                        XYZ end = wallData.EndPoint;
                        
                        // 確保起點和終點不相同
                        if (start.DistanceTo(end) < 0.01)
                        {
                            TaskDialog.Show("Warning", "Wall line too short, skipped.");
                            continue;
                        }
                        
                        Line wallLine = Line.CreateBound(start, end);
                        
                        // 計算牆高度（從 Level 往上 3 公尺）
                        double wallHeight = UnitUtils.ConvertToInternalUnits(3000, UnitTypeId.Millimeters);
                        
                        Wall wall = Wall.Create(doc, wallLine, wallType.Id, level.Id, wallHeight, 0.0, false, true);
                        
                        if (wall != null)
                            createdWalls++;
                    }
                    catch (Exception ex)
                    {
                        TaskDialog.Show("Warning", "Failed to create wall: " + ex.Message);
                    }
                }

                tx.Commit();
            }

            TaskDialog.Show("Done", string.Format("Created {0} columns and {1} walls from CAD link.", 
                createdColumns, createdWalls));
        }

        // -------------------------
        // 分析牆線配對
        // -------------------------
        private List<WallData> AnalyzeWallLines(List<Curve> wallLines)
        {
            List<WallData> wallDataList = new List<WallData>();
            List<bool> processed = new List<bool>(new bool[wallLines.Count]);
            
            double tolerance = 0.01; // 容差值（英尺）

            for (int i = 0; i < wallLines.Count; i++)
            {
                if (processed[i]) continue;

                Curve line1 = wallLines[i];
                XYZ start1 = line1.GetEndPoint(0);
                XYZ end1 = line1.GetEndPoint(1);
                XYZ dir1 = (end1 - start1).Normalize();

                // 尋找平行且接近的另一條線
                for (int j = i + 1; j < wallLines.Count; j++)
                {
                    if (processed[j]) continue;

                    Curve line2 = wallLines[j];
                    XYZ start2 = line2.GetEndPoint(0);
                    XYZ end2 = line2.GetEndPoint(1);
                    XYZ dir2 = (end2 - start2).Normalize();

                    // 檢查是否平行（方向向量點積接近 1 或 -1）
                    double dotProduct = Math.Abs(dir1.DotProduct(dir2));
                    if (dotProduct < 0.99) continue; // 不平行

                    // 計算兩線之間的距離
                    double dist1 = DistancePointToLine(start2, start1, end1);
                    double dist2 = DistancePointToLine(end2, start1, end1);
                    double avgDist = (dist1 + dist2) / 2.0;

                    // 如果距離合理（10mm ~ 500mm）
                    double distMM = UnitUtils.ConvertFromInternalUnits(avgDist, UnitTypeId.Millimeters);
                    if (distMM < 10 || distMM > 500) continue;

                    // 計算中心線
                    XYZ midStart = (start1 + start2) / 2.0;
                    XYZ midEnd = (end1 + end2) / 2.0;

                    // 確保線段有合理長度
                    double length = midStart.DistanceTo(midEnd);
                    if (length < 0.01) continue; // 太短的線段忽略

                    wallDataList.Add(new WallData
                    {
                        StartPoint = midStart,
                        EndPoint = midEnd,
                        Thickness = avgDist
                    });

                    processed[i] = true;
                    processed[j] = true;
                    break;
                }
            }

            return wallDataList;
        }

        // -------------------------
        // 計算點到線的距離
        // -------------------------
        private double DistancePointToLine(XYZ point, XYZ lineStart, XYZ lineEnd)
        {
            XYZ lineDir = (lineEnd - lineStart).Normalize();
            XYZ pointVec = point - lineStart;
            double projection = pointVec.DotProduct(lineDir);
            XYZ closestPoint = lineStart + lineDir * projection;
            return point.DistanceTo(closestPoint);
        }

        // -------------------------
        // 尋找或建立指定厚度的牆類型
        // -------------------------
        private WallType GetOrCreateWallType(Document doc, double thickness)
        {
            int thicknessMM = (int)Math.Round(UnitUtils.ConvertFromInternalUnits(thickness, UnitTypeId.Millimeters));
            string targetName = string.Format("Wall_{0}mm", thicknessMM);

            // 1. 先尋找是否已有相同厚度的類型
            var existingWallType = new FilteredElementCollector(doc)
                .OfClass(typeof(WallType))
                .Cast<WallType>()
                .FirstOrDefault(w => w.Name == targetName);

            if (existingWallType != null)
                return existingWallType;

            // 2. 尋找基本牆類型作為範本
            WallType baseWallType = new FilteredElementCollector(doc)
                .OfClass(typeof(WallType))
                .Cast<WallType>()
                .FirstOrDefault(w => w.Name.StartsWith("通用"));

            if (baseWallType == null)
            {
                // 如果找不到基本牆，使用任何牆類型
                baseWallType = new FilteredElementCollector(doc)
                    .OfClass(typeof(WallType))
                    .Cast<WallType>()
                    .FirstOrDefault();
            }

            if (baseWallType == null)
            {
                TaskDialog.Show("Error", "No wall type found in the project.");
                return null;
            }

            // 3. 複製並修改厚度
            try
            {
                WallType newWallType = baseWallType.Duplicate(targetName) as WallType;
                
                if (newWallType != null)
                {
                    // 取得複合結構
                    CompoundStructure structure = newWallType.GetCompoundStructure();
                    if (structure != null && structure.LayerCount > 0)
                    {
                        // 如果只有一層，直接修改
                        if (structure.LayerCount == 1)
                        {
                            structure.SetLayerWidth(0, thickness);
                        }
                        else
                        {
                            // 多層結構，找到結構層並修改
                            for (int i = 0; i < structure.LayerCount; i++)
                            {
                                if (structure.GetLayerFunction(i) == MaterialFunctionAssignment.Structure)
                                {
                                    structure.SetLayerWidth(i, thickness);
                                    break;
                                }
                            }
                            
                            // 如果沒找到結構層，修改第一層
                            if (structure.GetLayerFunction(0) != MaterialFunctionAssignment.Structure)
                            {
                                structure.SetLayerWidth(0, thickness);
                            }
                        }
                        
                        newWallType.SetCompoundStructure(structure);
                    }

                    return newWallType;
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Warning", "Failed to create wall type: " + ex.Message + "\nUsing base wall type.");
            }

            return baseWallType;
        }

        // -------------------------
        // 選擇 CAD Link (使用 TaskDialog)
        // -------------------------
        private ImportInstance SelectCADLink(List<ImportInstance> cadLinks)
        {
            if (cadLinks.Count == 1)
            {
                return cadLinks[0];
            }

            List<string> options = new List<string>();
            foreach (var link in cadLinks)
            {
                string displayName = link.Name;
                
                CADLinkType linkType = link.Document.GetElement(link.GetTypeId()) as CADLinkType;
                if (linkType != null)
                {
                    try
                    {
                        ExternalFileReference extRef = linkType.GetExternalFileReference();
                        if (extRef != null)
                        {
                            ModelPath path = extRef.GetPath();
                            string fileName = ModelPathUtils.ConvertModelPathToUserVisiblePath(path);
                            if (!string.IsNullOrEmpty(fileName))
                            {
                                displayName = System.IO.Path.GetFileName(fileName);
                            }
                        }
                    }
                    catch { }
                }
                
                options.Add(displayName);
            }

            TaskDialog td = new TaskDialog("Select CAD Link");
            td.MainInstruction = "Select the CAD link to process:";
            td.MainContent = "The macro will create columns from '-COL' layer and walls from '-WALL' layer.";
            td.CommonButtons = TaskDialogCommonButtons.Cancel;
            
            for (int i = 0; i < cadLinks.Count; i++)
            {
                td.AddCommandLink(TaskDialogCommandLinkId.CommandLink1 + i, 
                    string.Format("{0}", options[i]));
            }

            TaskDialogResult result = td.Show();
            
            int selectedIndex = (int)result - (int)TaskDialogResult.CommandLink1;
            if (selectedIndex >= 0 && selectedIndex < cadLinks.Count)
            {
                return cadLinks[selectedIndex];
            }
            
            return null;
        }

        // -------------------------
        // 分析從 Revit 讀取的 PolyLine 取得中心點、尺寸與旋轉角度
        // -------------------------
        private ColumnData AnalyzePolylineFromRevit(IList<XYZ> points)
        {
            if (points.Count != 5) return null;

            XYZ p1 = points[0];
            XYZ p2 = points[1];
            XYZ p3 = points[2];
            XYZ p4 = points[3];

            double cx = (p1.X + p2.X + p3.X + p4.X) / 4.0;
            double cy = (p1.Y + p2.Y + p3.Y + p4.Y) / 4.0;

            double len1 = p1.DistanceTo(p2);
            double len2 = p2.DistanceTo(p3);
            
            double width = Math.Min(len1, len2);
            double height = Math.Max(len1, len2);

            double dx = p2.X - p1.X;
            double dy = p2.Y - p1.Y;
            double rotation = Math.Atan2(dy, dx);
            
            if (len1 > len2)
                rotation += Math.PI / 2.0;

            return new ColumnData
            {
                Center = new XYZ(cx, cy, 0),
                Width = width,
                Height = height,
                Rotation = rotation
            };
        }

        // -------------------------
        // 尋找或建立指定尺寸的矩形柱類型
        // -------------------------
        private FamilySymbol GetOrCreateColumnType(Document doc, double width, double height)
        {
            int widthMM = (int)Math.Round(UnitUtils.ConvertFromInternalUnits(width, UnitTypeId.Millimeters));
            int heightMM = (int)Math.Round(UnitUtils.ConvertFromInternalUnits(height, UnitTypeId.Millimeters));
            
            string targetName = string.Format("{0}x{1}", widthMM, heightMM);

            var existingSymbol = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .OfCategory(BuiltInCategory.OST_StructuralColumns)
                .Cast<FamilySymbol>()
                .FirstOrDefault(s => s.Name == targetName);

            if (existingSymbol != null)
                return existingSymbol;

            Family rectColumnFamily = new FilteredElementCollector(doc)
                .OfClass(typeof(Family))
                .Cast<Family>()
                .FirstOrDefault(f => f.FamilyCategory.Id.Value == (int)BuiltInCategory.OST_StructuralColumns 
                                     && (f.Name.Contains("矩形") || f.Name.Contains("Rectangular") || f.Name.Contains("混凝土") || f.Name.Contains("Concrete")));

            if (rectColumnFamily == null)
            {
                rectColumnFamily = new FilteredElementCollector(doc)
                    .OfClass(typeof(Family))
                    .Cast<Family>()
                    .FirstOrDefault(f => f.FamilyCategory.Id.Value == (int)BuiltInCategory.OST_StructuralColumns);
            }

            if (rectColumnFamily == null)
                return null;

            FamilySymbol baseSymbol = null;
            foreach (ElementId symId in rectColumnFamily.GetFamilySymbolIds())
            {
                baseSymbol = doc.GetElement(symId) as FamilySymbol;
                if (baseSymbol != null) break;
            }

            if (baseSymbol == null)
                return null;

            try
            {
                FamilySymbol newSymbol = baseSymbol.Duplicate(targetName) as FamilySymbol;
                
                if (newSymbol != null)
                {
                    Parameter paramB = newSymbol.LookupParameter("b");
                    Parameter paramH = newSymbol.LookupParameter("h");
                    
                    if (paramB == null) paramB = newSymbol.LookupParameter("寬度");
                    if (paramH == null) paramH = newSymbol.LookupParameter("深度");
                    
                    if (paramB == null) paramB = newSymbol.LookupParameter("Width");
                    if (paramH == null) paramH = newSymbol.LookupParameter("Depth");

                    if (paramB != null && !paramB.IsReadOnly)
                        paramB.Set(width);
                    
                    if (paramH != null && !paramH.IsReadOnly)
                        paramH.Set(height);

                    return newSymbol;
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Warning", "Failed to create new column type: " + ex.Message);
            }

            return baseSymbol;
        }
    }
}