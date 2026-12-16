using System;

namespace Pomp.Features.RemoteChannels.Adapters
{
    /// <summary>Mattermost: a bot account or personal access token over REST API v4 and the WebSocket event stream.</summary>
    public sealed class MattermostChannelFactory : IRemoteChannelFactory
    {
        public const string TypeId = "mattermost";

        public ChannelTypeInfo Info { get; } = new ChannelTypeInfo
        {
            Id = TypeId,
            Name = "Mattermost",
            Order = 40,
            // Mattermost takes every "/" message as one of its own slash commands.
            CommandPrefix = "!",
            Help = "1. Create a bot account (System Console → Integrations → Bot Accounts) or a personal access token for a user.\n"
                + "2. Paste the server address and the token here.\n"
                + "3. Add the bot to the channels it should read (direct messages always reach it).\n"
                + "4. Pair: send the bot !pair CODE in a direct message (Mattermost keeps / for its own commands, so POMP's commands start with !, e.g. !help).\n"
                + "In channels it answers when mentioned (@bot), in threads it posted in, and to ! commands. "
                + "Mattermost has no buttons here: approvals and choices are answered with numbers.",
            HelpKo = "1. 봇 계정(시스템 콘솔 → 통합 → 봇 계정)을 만들거나 사용자의 개인 액세스 토큰을 만듭니다.\n"
                + "2. 서버 주소와 토큰을 여기에 붙여 넣습니다.\n"
                + "3. 봇이 읽을 채널에 봇을 추가합니다(DM은 언제나 받습니다).\n"
                + "4. 봇에게 DM으로 !pair 코드를 보내 페어링합니다(Mattermost는 /를 자체 명령에 쓰므로 POMP 명령은 !help처럼 !로 시작합니다).\n"
                + "채널에서는 멘션(@봇), 봇이 글을 쓴 스레드, ! 명령에만 답합니다. "
                + "Mattermost에서는 버튼을 쓰지 않으므로 승인과 선택은 번호로 답합니다.",
            Capabilities = MattermostChannelAdapter.Capabilities(),
            Fields = new[]
            {
                new ChannelConfigField
                {
                    Key = MattermostChannelAdapter.ServerUrlKey,
                    Label = "Server URL",
                    LabelKo = "서버 주소",
                    Type = ChannelFieldType.Url,
                    Required = true,
                    Placeholder = "https://chat.example.com",
                },
                new ChannelConfigField
                {
                    Key = MattermostChannelAdapter.TokenKey,
                    Label = "Access token",
                    LabelKo = "액세스 토큰",
                    Type = ChannelFieldType.Secret,
                    Required = true,
                },
            },
        };

        public IRemoteChannelAdapter Create(RemoteChannelContext context) =>
            new MattermostChannelAdapter(context ?? throw new ArgumentNullException(nameof(context)));
    }
}
