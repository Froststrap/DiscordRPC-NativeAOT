
using System.Text.Json;
using System.Text.Json.Serialization;
using DiscordRPC.Helper;

namespace DiscordRPC.RPC.Payload
{
    /// <summary>
    /// The payload that is sent by the client to discord for events such as setting the rich presence.
    /// <para>
    /// SetPresence
    /// </para>
    /// </summary>
    internal class ArgumentPayload : IPayload
    {
        /// <summary>
        /// The data the server sent too us
        /// </summary>
        /// <remarks>Null when there are no arguments, so they're left out of the frame: a default <see cref="JsonElement"/> can't be serialized.</remarks>
        [JsonPropertyName("args")]
        public JsonElement? Arguments { get; set; }

        public ArgumentPayload() { }
        public ArgumentPayload(object args, long nonce) : base(nonce)
        {
            SetObject(args);
        }

        /// <summary>
        /// Sets the object stored within the data.
        /// </summary>
        /// <param name="obj"></param>
        public void SetObject(object obj)
        {
            Arguments = JsonSerializer.SerializeToElement(obj, obj.GetType(), DiscordJsonContext.Default);
        }

        public override string ToString()
        {
            return "Argument " + base.ToString();
        }
    }
}

