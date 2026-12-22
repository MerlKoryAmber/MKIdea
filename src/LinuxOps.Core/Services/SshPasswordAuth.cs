using Renci.SshNet;

namespace LinuxOps.Services;

/// <summary>
/// Вход по паролю двумя способами: password и keyboard-interactive (его требуют F5 BIG-IP и серверы с «PasswordAuthentication no»).
/// Пароль, отвергнутый первым способом, вторым не повторяется: иначе одна опечатка считалась бы сервером за две попытки
/// и быстрее блокировала учётку.
/// </summary>
internal static class SshPasswordAuth
{
    public static AuthenticationMethod[] Build(string user, string password)
    {
        var plain = new PasswordOnce(user, password);
        return [plain, new Interactive(user, password, plain)];
    }

    private sealed class PasswordOnce(string user, string password) : PasswordAuthenticationMethod(user, password)
    {
        public bool Rejected { get; private set; }

        public override AuthenticationResult Authenticate(Session session)
        {
            var result = base.Authenticate(session);
            Rejected = result == AuthenticationResult.Failure;
            return result;
        }
    }

    private sealed class Interactive : KeyboardInteractiveAuthenticationMethod
    {
        private readonly PasswordOnce _plain;
        private bool _answered;

        public Interactive(string user, string password, PasswordOnce plain) : base(user)
        {
            _plain = plain;
            AuthenticationPrompt += (_, e) =>
            {
                // пароль — на первый скрытый вопрос; на остальные (код 2FA и т. п.) его не отправляем
                foreach (var p in e.Prompts)
                {
                    var secret = !p.IsEchoed || p.Request.Contains("password", StringComparison.OrdinalIgnoreCase);
                    p.Response = secret && !_answered ? password : "";
                    _answered |= secret;
                }
            };
        }

        public override AuthenticationResult Authenticate(Session session)
        {
            if (_plain.Rejected) return AuthenticationResult.Failure;
            _answered = false;
            return base.Authenticate(session);
        }
    }
}
