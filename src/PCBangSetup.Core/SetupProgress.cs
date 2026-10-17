namespace PCBangSetup.Core;

public enum SetupActivity { Idle, SettingUp, CleaningUp, Cleaned, CleanupIncomplete }
public enum ProgressTone { Neutral, Active, Waiting, Success, Error }

public sealed record SetupProgressSnapshot(int Automatic, int Manual, int Skipped, int Total,
    string Heading, string Detail, ProgressTone Tone, bool IsIndeterminate, SetupActivity Activity)
{
    public int Resolved => Automatic + Manual + Skipped;
    public int Percent => Activity == SetupActivity.Cleaned ? 100 : Activity == SetupActivity.CleanupIncomplete || Total == 0 ? 0 : Resolved * 100 / Total;
    public string PercentText => Activity switch
    {
        SetupActivity.Cleaned => "완료", SetupActivity.CleanupIncomplete => "확인 필요",
        _ => IsIndeterminate ? "정리 중" : $"{Percent}%"
    };
    public string CountText => Activity switch
    {
        SetupActivity.CleaningUp => "정확한 진행 비율을 알 수 없는 작업입니다.",
        SetupActivity.Cleaned => "전용 환경 정리를 완료했습니다.",
        SetupActivity.CleanupIncomplete => "본창의 정리 결과를 확인해 주세요.",
        _ => $"{Resolved}/{Total} 처리 · 자동 완료 {Automatic} · 직접 확인 {Manual} · 건너뜀 {Skipped}"
    };
}

/// <summary>Counts actual step states, never elapsed time or unverified login submissions.</summary>
public static class SetupProgress
{
    public static SetupProgressSnapshot Capture(IReadOnlyDictionary<string, StepState> states, SetupActivity activity)
    {
        var rows = SetupCatalog.Steps.Select(s => (s.Name, State: states.GetValueOrDefault(s.Id))).ToArray();
        int automatic = rows.Count(s => s.State == StepState.Completed);
        int manual = rows.Count(s => s.State == StepState.UserConfirmed);
        int skipped = rows.Count(s => s.State == StepState.Skipped);
        SetupProgressSnapshot Result(string heading, string detail, ProgressTone tone, bool indeterminate = false) =>
            new(automatic, manual, skipped, rows.Length, heading, detail, tone, indeterminate, activity);
        if (activity == SetupActivity.CleaningUp)
            return Result("해제 및 정리 중", "전용 환경의 정리가 끝날 때까지 기다려 주세요.", ProgressTone.Active, true);
        if (activity == SetupActivity.Cleaned)
            return new(0, 0, 0, rows.Length, "정리 완료", "원본 보관함과 일반 다운로드 파일은 보존했습니다.", ProgressTone.Success, false, activity);
        if (activity == SetupActivity.CleanupIncomplete)
            return Result("정리 확인 필요", "본창에서 남은 정리 항목을 확인해 주세요.", ProgressTone.Error);
        var active = rows.FirstOrDefault(s => s.State is StepState.Running or StepState.WaitingForUser);
        if (active.State == StepState.WaitingForUser)
            return Result("입력 대기", active.Name + " · 본창 또는 전용 브라우저를 확인해 주세요.", ProgressTone.Waiting);
        if (active.State == StepState.Running)
            return Result("세팅 진행 중", active.Name + " 준비 중", ProgressTone.Active);
        if (activity == SetupActivity.SettingUp)
            return Result("세팅 준비 중", "다음 항목을 확인하고 있습니다.", ProgressTone.Active);
        int failed = rows.Count(s => s.State == StepState.Failed);
        if (failed > 0) return Result("확인 필요", $"실패 {failed}개 · 본창에서 미완료 항목을 재시도할 수 있습니다.", ProgressTone.Error);
        if (rows.Any(s => s.State == StepState.Cancelled))
            return Result("세팅 중단", "완료한 항목은 보존했습니다. 본창에서 이어갈 수 있습니다.", ProgressTone.Waiting);
        if (automatic + manual + skipped == rows.Length)
            return Result(skipped > 0 ? "세팅 처리 종료" : "세팅 완료",
                skipped > 0 ? $"건너뛴 항목 {skipped}개가 있습니다. 필요하면 재시도해 주세요." : "치지직과 YouTube를 이용할 수 있습니다.",
                skipped > 0 ? ProgressTone.Waiting : ProgressTone.Success);
        return Result("세팅 대기", "세팅을 시작하면 진행도를 여기에 표시합니다.", ProgressTone.Neutral);
    }
}
