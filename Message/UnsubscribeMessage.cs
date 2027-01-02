using DiscordRPC.RPC.Payload;

namespace DiscordRPC.Message
{
    /// <summary>
    /// Called as validation of a subscribe
    /// </summary>
    public class UnsubscribeMessage : IMessage
    {
        /// <summary>
        /// The type of message received from discord
        /// </summary>
        public override MessageType Type { get { return MessageType.Unsubscribe; } }

        /// <summary>
        /// The event that was subscribed too.
        /// </summary>
        public EventType Event { get; internal set; }

        internal UnsubscribeMessage(ServerEvent evt)
        {
            switch (evt)
            {
                case ServerEvent.ActivityJoin:
                    Event = EventType.Join;
                    break;

                case ServerEvent.ActivityJoinRequest:
                    Event = EventType.JoinRequest;
                    break;

#pragma warning disable CS0618
                case ServerEvent.ActivitySpectate:
                    Event = EventType.Spectate;
                    break;
#pragma warning restore CS0618

                default:
                    Event = EventType.None;
                    break;
            }
        }
    }
}
