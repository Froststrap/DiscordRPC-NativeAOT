using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DiscordRPC.RPC.Payload;

namespace DiscordRPC.RPC.Commands
{
    internal class CloseCommand : ICommand
    {
        public IPayload PreparePayload(long nonce)
        {
            return new ArgumentPayload()
            {
                Command = Command.Dispatch,
                Nonce = null
            };
        }
    }
}
