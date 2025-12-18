Revit 2026 Macro solution: import columns from AutoCAD

Features:
1. Create columns if there are 4 points polylines found in "-COL" layer.
2. Create walls if there are pairs of parallel lines found in "-WALL" layer.
3. The autocad command "boply" is super, therefore, use it as boundary of Slabs are wonderful. 

How to test:
1. Clone this repository into:
C:\ProgramData\Autodesk\Revit\Macros\2026\Revit\AppHookup\ImportColumnsFromACAD\Source\

2. Open revit 2026, start a structure project. Sample: 908-1Model.rvt
3. Link the CAD file: 1F-SE-plan.dwg
4. Compile the Macro.
5. Execute the Macro.

Note: 

1. Originally, this Macro was planned to be an Add-in. To get the active autocad file entities via opened Autocad application using COM. After test and inquiry, the conclusion is give up the COM, and using the link CAD file instead.

2. The algorithm to get the paralell lines for wall creation is poor and not digged deeper.
2. The algorithm to get the boundary lines for slab creation is tried and fail, needs to be upgraded further.


