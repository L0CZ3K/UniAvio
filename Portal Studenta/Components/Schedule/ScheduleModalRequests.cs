namespace Portal_Studenta.Components.Schedule;

public sealed record ScheduleAddEventRequest(
    string Title,
    string Desc,
    DateTime Start,
    DateTime End,
    string Place,
    bool IsGlobal,
    bool IsImportant);

public sealed record ScheduleTaskExamRequest(
    string Title,
    string Desc,
    bool IsGlobal);

public sealed record ScheduleMoveRequest(
    DateTime NewStart,
    DateTime NewEnd);

public sealed record ScheduleRoomRequest(
    string NewRoom,
    string Scope);

public sealed record ScheduleExportRequest(
    string Scope,
    bool WithAlarms);
