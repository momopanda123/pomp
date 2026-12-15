using System;

namespace Pomp.Features.RemoteChannels.Adapters
{
    /// <summary>Matrix: a bot user's access token over the Client-Server API v3 (<c>/sync</c> long polling).</summary>
    public sealed class MatrixChannelFactory : IRemoteChannelFactory
    {
        public const string TypeId = "matrix";

        public ChannelTypeInfo Info { get; } = new ChannelTypeInfo
        {
            Id = TypeId,
            Name = "Matrix",
            Order = 50,
            Help = "1. Create a user for the bot on your homeserver.\n"
                + "2. Get its access token: sign in once (Element: Settings → Help & About → Access token, and keep that session) or call the login API.\n"
                + "3. Paste the homeserver address and the token here.\n"
                + "4. Start a direct chat with the bot: it accepts direct-chat invitations itself. To use it in a room, set \"Accept invitations\" to all before inviting it (off: it joins nothing; add it to rooms yourself).\n"
                + "In rooms it answers when mentioned, to replies to its messages, and to / or ! commands. "
                + "End-to-end encrypted rooms are not supported: use an unencrypted room or a direct chat without encryption.",
            HelpKo = "1. 홈서버에 봇으로 쓸 사용자를 만듭니다.\n"
                + "2. 그 사용자의 액세스 토큰을 받습니다. 한 번 로그인해(Element: 설정 → 도움말 및 정보 → 액세스 토큰, 그 세션은 로그아웃하지 않음) 복사하거나 로그인 API로 받습니다.\n"
                + "3. 홈서버 주소와 토큰을 여기에 붙여 넣습니다.\n"
                + "4. 봇과 DM을 시작합니다. DM 초대는 봇이 스스로 받습니다. 방에서 쓰려면 \"초대 수락\"을 all로 바꾼 뒤 초대합니다(off: 스스로 들어가지 않으므로 방에 직접 넣습니다).\n"
                + "방에서는 멘션, 봇 메시지에 대한 답장, / · ! 명령에만 답합니다. "
                + "종단 간 암호화된 방은 지원하지 않습니다. 암호화하지 않은 방이나 DM을 쓰세요.",
            Capabilities = MatrixChannelAdapter.Capabilities(),
            Fields = new[]
            {
                new ChannelConfigField
                {
                    Key = MatrixChannelAdapter.HomeserverUrlKey,
                    Label = "Homeserver URL",
                    LabelKo = "홈서버 주소",
                    Type = ChannelFieldType.Url,
                    Required = true,
                    Placeholder = "https://matrix.example.org",
                },
                new ChannelConfigField
                {
                    Key = MatrixChannelAdapter.AccessTokenKey,
                    Label = "Access token",
                    LabelKo = "액세스 토큰",
                    Type = ChannelFieldType.Secret,
                    Required = true,
                },
                new ChannelConfigField
                {
                    Key = MatrixChannelAdapter.AutoJoinKey,
                    Label = "Accept invitations",
                    LabelKo = "초대 수락",
                    Type = ChannelFieldType.Select,
                    Options = new[] { MatrixChannelAdapter.JoinDirect, MatrixChannelAdapter.JoinAll, MatrixChannelAdapter.JoinOff },
                    Default = MatrixChannelAdapter.JoinDirect,
                },
            },
        };

        public IRemoteChannelAdapter Create(RemoteChannelContext context) =>
            new MatrixChannelAdapter(context ?? throw new ArgumentNullException(nameof(context)));
    }
}
