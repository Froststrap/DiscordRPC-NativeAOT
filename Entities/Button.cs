using DiscordRPC.Exceptions;
using DiscordRPC.Helper;
using System.Text.Json.Serialization;
using System;
using System.Text;

namespace DiscordRPC
{
    /// <summary>
    /// A Rich Presence button.
    /// </summary>
    public class Button
    {
        /// <summary>
        /// Text shown on the button
        /// <para>Max 31 bytes.</para>
        /// </summary>
        [JsonPropertyName("label")]
        public string Label
        {
            get { return _label; }
            set
            {
                if (!BaseRichPresence.ValidateString(value, out string validatedValue, true, 31, Encoding.UTF8))
                    throw new StringOutOfRangeException(31);

                _label = validatedValue;
            }
        }
        private string _label;

        /// <summary>
        /// The URL opened when clicking the button.
        /// <para>Max 512 characters.</para>
        /// </summary>
        [JsonPropertyName("url")]
        public string Url
        {
            get { return _url; }
            set
            {
                if (!BaseRichPresence.ValidateString(value, out string validatedValue, false, 512))
                    throw new StringOutOfRangeException(512);

                if (!BaseRichPresence.ValidateUrl(validatedValue))
                    throw new ArgumentException("Url must be a valid URI");

                _url = validatedValue;
            }
        }
        private string _url;
    }

}
