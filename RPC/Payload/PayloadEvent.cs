
using System.Text.Json;
using System.Text.Json.Serialization;
using DiscordRPC.Helper;

namespace DiscordRPC.RPC.Payload
{
    /// <summary>
    /// Used for Discord IPC Events
    /// </summary>
    internal class EventPayload : IPayload
    {
        /// <summary>
        /// The data the server sent too us. Null when there is none: payloads we send (such as SUBSCRIBE) have no data,
        /// and a default <see cref="JsonElement"/> can't be serialized, so it must be left out of the frame instead.
        /// </summary>
        [JsonPropertyName("data")]
        public JsonElement? Data { get; set; }

        /// <summary>
        /// The type of event the server sent
        /// </summary>
        [JsonPropertyName("evt")]
        public ServerEvent? Event { get; set; }

        /// <summary>
        /// Creates a payload with empty data
        /// </summary>
		public EventPayload() : base() { }

        /// <summary>
        /// Creates a payload with empty data and a set nonce
        /// </summary>
        /// <param name="nonce"></param>
		public EventPayload(long nonce) : base(nonce) { }

        /// <summary>
        /// Gets the object stored within the Data
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns></returns>
        public T GetObject<T>()
        {
            if (!HasData)
                return default;

            return Data.Value.Deserialize(typeof(T), DiscordJsonContext.Default) is T value ? value : default;
        }

        /// <summary>
        /// Whether the server sent any (non-null) data
        /// </summary>
        [JsonIgnore]
        public bool HasData => Data is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) };

        /// <summary>
        /// Converts the object into a human readable string
        /// </summary>
        /// <returns></returns>
		public override string ToString()
        {
            return "Event " + base.ToString() + ", Event: " + (Event.HasValue ? Event.ToString() : "N/A");
        }
    }
}
