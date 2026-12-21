namespace VisionInspectionApp.Application.Tools;

public enum VisionToolExecutionStage
{
    PreFlow = 0,
    Origin = 1,
    FeatureExtraction = 2,
    GeometryCreation = 3,
    Measurement = 4,
    Inspection = 5,
    Identification = 6,
    Logic = 7,
    PostFlow = 8
}
