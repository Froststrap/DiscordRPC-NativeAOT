using DiscordRPC.Exceptions;
using System.Text.Json.Serialization;
using System;

namespace DiscordRPC
{
    /// <summary>
    /// Information about the pictures used in the Rich Presence.
    /// </summary>
    [Serializable]
    public class Assets
    {
        private const string EXTERNAL_KEY_PREFIX = "mp:external";

        #region Large Image
        /// <summary>
        /// Name of the uploaded image for the large profile artwork.
        /// <para>Max 256 characters.</para>
        /// </summary>
        /// <remarks>Allows URL to directly link to images.</remarks>
        [JsonPropertyName("large_image")]
        public string LargeImageKey
        {
            get { return _largeImageKey; }
            set
            {
                if (!BaseRichPresence.ValidateString(value, out string validatedValue, false, 256))
                    throw new StringOutOfRangeException(256);

                _largeImageKey = validatedValue;

                //Reset the large image ID
                LargeImageID = null;
                IsLargeImageKeyExternal = false;
            }
        }
        private string _largeImageKey;

        /// <summary>
        /// The tooltip for the large square image. For example, "Summoners Rift" or "Horizon Lunar Colony".
        /// <para>Max 128 characters.</para>
        /// </summary>
        [JsonPropertyName("large_text")]
        public string LargeImageText
        {
            get { return _largeImageText; }
            set
            {
                if (!BaseRichPresence.ValidateString(value, out string validatedValue, false, 128))
                    throw new StringOutOfRangeException(128);

                _largeImageText = validatedValue;
            }
        }
        private string _largeImageText;

        /// <summary>
        /// URL that is linked to when clicking on the large image in the activity card.
        /// <para>Max 256 characters.</para>
        /// </summary>
        [JsonPropertyName("large_url")]
        public string LargeImageUrl
        {
            get { return _largeImageUrl; }
            set
            {
                if (!BaseRichPresence.ValidateString(value, out string validatedValue, false, 256))
                    throw new StringOutOfRangeException(256);

                if (!BaseRichPresence.ValidateUrl(validatedValue))
                    throw new ArgumentException("Url must be a valid URI");

                _largeImageUrl = validatedValue;
            }
        }
        private string _largeImageUrl;

        /// <summary>
        /// The ID of the large image. This is only set after Update Presence and will automatically become null when <see cref="LargeImageKey"/> is changed.
        /// </summary>
        [JsonIgnore]
        public string LargeImageID { get; private set; }

        /// <summary>
        /// Gets if the large square image is from an external link
        /// </summary>
        [JsonIgnore]
        public bool IsLargeImageKeyExternal { get; private set; }
        #endregion

        #region Small Image
        /// <summary>
        /// Name of the uploaded image for the small profile artwork.
        /// <para>Max 256 characters.</para>
        /// </summary>
        /// <remarks>Allows URL to directly link to images.</remarks>
        [JsonPropertyName("small_image")]
        public string SmallImageKey
        {
            get { return _smallImageKey; }
            set
            {
                if (!BaseRichPresence.ValidateString(value, out string validatedValue, false, 256))
                    throw new StringOutOfRangeException(256);

                _smallImageKey = validatedValue;

                //Reset the small image id
                SmallImageID = null;
                IsSmallImageKeyExternal = false;
            }
        }
        private string _smallImageKey;

        /// <summary>
        /// The tooltip for the small circle image. For example, "LvL 6" or "Ultimate 85%".
        /// <para>Max 128 characters.</para>
        /// </summary>
        [JsonPropertyName("small_text")]
        public string SmallImageText
        {
            get { return _smallImageText; }
            set
            {
                if (!BaseRichPresence.ValidateString(value, out string validatedValue, false, 128))
                    throw new StringOutOfRangeException(128);

                _smallImageText = validatedValue;
            }
        }
        private string _smallImageText;

        /// <summary>
        /// URL that is linked to when clicking on the small image in the activity card.
        /// <para>Max 256 characters.</para>
        /// </summary>
        [JsonPropertyName("small_url")]
        public string SmallImageUrl
        {
            get { return _smallImageUrl; }
            set
            {
                if (!BaseRichPresence.ValidateString(value, out string validatedValue, false, 256))
                    throw new StringOutOfRangeException(256);

                if (!BaseRichPresence.ValidateUrl(validatedValue))
                    throw new ArgumentException("Url must be a valid URI");

                _smallImageUrl = validatedValue;
            }
        }
        private string _smallImageUrl;

        /// <summary>
        /// The ID of the small image. This is only set after Update Presence and will automatically become null when <see cref="SmallImageKey"/> is changed.
        /// </summary>
        [JsonIgnore]
        public string SmallImageID { get; private set; }

        /// <summary>
        /// Gets if the small profile artwork is from an external link
        /// </summary>
        [JsonIgnore]
        public bool IsSmallImageKeyExternal { get; private set; }
        #endregion


        /// <summary>
        /// Merges this asset with the other, taking into account for ID's instead of keys.
        /// </summary>
        /// <param name="other"></param>
        internal void Merge(Assets other)
        {
            //Guard against Discord sending null assets in presence updates
            if (other == null)
            {
                _smallImageText = null;
                _smallImageUrl = null;
                _largeImageText = null;
                _largeImageUrl = null;

                _largeImageKey = null;
                _smallImageKey = null;

                LargeImageID = null;
                SmallImageID = null;

                IsLargeImageKeyExternal = false;
                IsSmallImageKeyExternal = false;

                return;
            }

            //Copy over the names
            _smallImageText = other._smallImageText;
            _smallImageUrl = other._smallImageUrl;
            _largeImageText = other._largeImageText;
            _largeImageUrl = other._largeImageUrl;

            //Convert the Large Key
            string largeKey = other._largeImageKey ?? "";
            if (largeKey.StartsWith(EXTERNAL_KEY_PREFIX))
            {
                IsLargeImageKeyExternal = true;
                LargeImageID = largeKey;
            }
            else if (ulong.TryParse(largeKey, out _))
            {
                IsLargeImageKeyExternal = false;
                LargeImageID = largeKey;
            }
            else
            {
                IsLargeImageKeyExternal = false;
                LargeImageID = null;
                _largeImageKey = largeKey;
            }

            //Convert the Small Key
            //  TODO: Make this a function
            string smallKey = other._smallImageKey ?? "";
            if (smallKey.StartsWith(EXTERNAL_KEY_PREFIX))
            {
                IsSmallImageKeyExternal = true;
                SmallImageID = smallKey;
            }
            else if (ulong.TryParse(smallKey, out _))
            {
                IsSmallImageKeyExternal = false;
                SmallImageID = smallKey;
            }
            else
            {
                IsSmallImageKeyExternal = false;
                SmallImageID = null;
                _smallImageKey = smallKey;
            }
        }
    }
}
