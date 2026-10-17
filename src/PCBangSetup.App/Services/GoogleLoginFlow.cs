using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public enum IdentifierResult { Missing, Submitted, PasswordPage }

/// <summary>Tracks submissions separately from finding a login page. Checkpoints happen before
/// sending a submit action so recovery cannot submit the same password a second time.</summary>
public static class GoogleLoginFlow
{
    public static async Task RunAsync(int phase, Action<int> checkpoint,
        Func<CancellationToken, Task<bool>> verify,
        Func<CancellationToken, Task> openLogin,
        Func<Action, CancellationToken, Task<IdentifierResult>> identifier,
        Func<Action, CancellationToken, Task<bool>> password,
        CancellationToken token)
    {
        if (await verify(token)) return;
        if (phase <= 0)
        {
            await openLogin(token);
            var result = await identifier(() => { phase = 1; checkpoint(phase); }, token);
            if (result == IdentifierResult.Missing)
                throw new UserActionRequiredException("Google 이메일 자동 입력을 아직 완료하지 못했습니다. 전용 Brave의 이메일 입력 화면에서 ‘다시 확인’을 눌러 주세요. 아직 비밀번호를 제출하지 않았으며 추가 인증 대기 단계가 아닙니다.", loginInputPending: true);
            if (result == IdentifierResult.PasswordPage) { phase = 1; checkpoint(phase); }
        }
        if (phase == 1)
        {
            bool submitted = await password(() => { phase = 2; checkpoint(phase); }, token);
            if (!submitted)
            {
                if (await verify(token)) return;
                throw new UserActionRequiredException("Google 이메일 이후 비밀번호 입력 화면을 기다리고 있습니다. 비밀번호는 아직 제출하지 않았습니다. 전용 Brave에서 화면 전환이나 계정 선택을 확인한 뒤 ‘다시 확인’을 눌러 주세요.", loginInputPending: true);
            }
        }
        if (await verify(token)) return;
        throw new UserActionRequiredException("Google 비밀번호 제출을 시도했습니다. 전용 Brave에서 로그인 결과를 확인하고 추가 인증이 표시되면 직접 완료해 주세요. 비밀번호를 다시 제출하지 않고 최대 10분간 완료를 자동 확인합니다.");
    }
}
