using System.Text.Json;
using System.Text.Json.Serialization;

namespace Portal_Studenta.Models
{
    public sealed class UsosUserTitlesDto
    {
        [JsonPropertyName("before")]
        public string? Before { get; set; }

        [JsonPropertyName("after")]
        public string? After { get; set; }
    }

    public sealed class UsosLecturerDto
    {
        [JsonPropertyName("id")]
        public JsonElement Id { get; set; }

        [JsonPropertyName("first_name")]
        public string? FirstName { get; set; }

        [JsonPropertyName("last_name")]
        public string? LastName { get; set; }

        [JsonPropertyName("titles")]
        public UsosUserTitlesDto? Titles { get; set; }

        public string GetIdString()
        {
            return Id.ValueKind switch
            {
                JsonValueKind.String => (Id.GetString() ?? string.Empty).Trim(),
                JsonValueKind.Number => Id.GetRawText().Trim(),
                _ => string.Empty
            };
        }
    }
}
