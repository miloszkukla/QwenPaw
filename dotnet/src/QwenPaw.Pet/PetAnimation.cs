namespace QwenPaw.Pet;

/// <summary>Atlas row order from the bundled plugin's sprites.py.</summary>
public enum PetState
{
    Idle, RunningRight, RunningLeft, Waving, Jumping, Failed, Waiting, Running, Review
}

public enum PetEvent
{
    Received, Running, FirstToken, ToolDetected, ToolResult, Done, Cancelled, Error,
    ApprovalPending, ApprovalApproved, ApprovalDenied, ApprovalTimedOut,
    ApprovalResolved, ApprovalBulkCancel, Idle
}

/// <summary>Pixel coordinates in the source image, with the remaining hold for this frame.</summary>
public readonly record struct PetFrame(int X, int Y, int Width, int Height, int Index, int DelayMilliseconds);

public readonly record struct PetAnimationSpec(int Row, int Frames, int FrameMilliseconds, int LastMilliseconds)
{
    public int CycleMilliseconds => (Frames - 1) * FrameMilliseconds + LastMilliseconds;
}

/// <summary>Pure clock-driven sprite selection. The host owns painting and scheduling.</summary>
public static class PetAnimation
{
    public const int CellWidth = 192;
    public const int CellHeight = 208;
    public const int Columns = 8;
    public const int Rows = 9;
    public const int AtlasWidth = CellWidth * Columns;
    public const int AtlasHeight = CellHeight * Rows;

    public static PetAnimationSpec GetSpec(PetState state) => state switch
    {
        PetState.Idle => new(0, 6, 280, 480),
        PetState.RunningRight => new(1, 8, 120, 220),
        PetState.RunningLeft => new(2, 8, 120, 220),
        PetState.Waving => new(3, 4, 140, 320),
        PetState.Jumping => new(4, 5, 140, 280),
        PetState.Failed => new(5, 8, 150, 300),
        PetState.Waiting => new(6, 6, 150, 300),
        PetState.Running => new(7, 6, 120, 220),
        PetState.Review => new(8, 6, 150, 320),
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    public static PetFrame FrameAt(PetState state, TimeSpan elapsed, bool reducedMotion = false)
    {
        var spec = GetSpec(state);
        var milliseconds = Math.Max(0, elapsed.Ticks / TimeSpan.TicksPerMillisecond);
        var position = reducedMotion ? 0 : (int)(milliseconds % spec.CycleMilliseconds);
        var frame = Math.Min(spec.Frames - 1, position / spec.FrameMilliseconds);
        var end = frame == spec.Frames - 1 ? spec.CycleMilliseconds : (frame + 1) * spec.FrameMilliseconds;
        return new(frame * CellWidth, spec.Row * CellHeight, CellWidth, CellHeight, frame,
            reducedMotion ? 0 : end - position);
    }

    public static PetState StateFor(PetEvent kind) => kind switch
    {
        PetEvent.Received => PetState.Jumping,
        PetEvent.Running or PetEvent.ToolDetected or PetEvent.ApprovalApproved => PetState.Running,
        PetEvent.FirstToken => PetState.RunningRight,
        PetEvent.ToolResult or PetEvent.ApprovalPending => PetState.Review,
        PetEvent.Done => PetState.Waving,
        PetEvent.Cancelled => PetState.Waiting,
        PetEvent.Error or PetEvent.ApprovalTimedOut => PetState.Failed,
        PetEvent.Idle or PetEvent.ApprovalDenied or PetEvent.ApprovalResolved or PetEvent.ApprovalBulkCancel => PetState.Idle,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>Fixed, local text only. No chat identifiers or event payloads enter the display.</summary>
    public static string Caption(PetEvent kind) => kind switch
    {
        PetEvent.Received => "New message",
        PetEvent.Running => "Thinking",
        PetEvent.FirstToken => "Replying",
        PetEvent.ToolDetected => "Using a tool",
        PetEvent.ToolResult => "Tool result",
        PetEvent.Done => "Done",
        PetEvent.Cancelled => "Interrupted",
        PetEvent.Error => "Run failed",
        PetEvent.ApprovalPending => "Approval required",
        PetEvent.ApprovalApproved => "Approved",
        PetEvent.ApprovalDenied => "Denied",
        PetEvent.ApprovalTimedOut => "Approval timed out",
        PetEvent.ApprovalResolved => "Approval resolved",
        PetEvent.ApprovalBulkCancel => "Approvals cancelled",
        PetEvent.Idle => "",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
