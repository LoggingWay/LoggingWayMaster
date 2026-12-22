using LoggingWay.Contracts;
using LoggingWayMaster.Auth;
using LoggingWayMaster.Data;
using Lumina;
using MessagePack;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using System.Security.Claims;

namespace LoggingWayMaster.Api;

public static class PlateEndpoints
{
    // Row ids and a few short strings
    private const int MaxPlateBytes = 64 * 1024;
    // Lossy WebP at most 840px tall, animated over 3s when the weapon has VFX
    private const int MaxPortraitBytes = 8 * 1024 * 1024;
    // Room for the multipart boundaries and headers on top of both parts
    private const int MaxRequestBytes = MaxPlateBytes + MaxPortraitBytes + 64 * 1024;

    public static void MapPlateEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapPut("me/plate", UploadPlate)
            .RequireAuthorization()
            .RequireRateLimiting(RateLimits.Uploads)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));
    }

    // Multipart with a "plate" part (AdventurePlateUpload, MessagePack) and a "portrait" part (WebP). The plate part has
    // no file name, so the form reader would turn it into a string: the sections are read by hand instead.
    // Replaces the character's previous plate, unless that one was captured later
    private static async Task<IResult> UploadPlate(HttpRequest request, ClaimsPrincipal principal, LoggingwayDbContext db, GameData gameData, CancellationToken ct)
    {
        var userId = principal.UserId();
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
            || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value is not { Length: > 0 } boundary)
            return ApiResults.Error(415, "Plates must be sent as multipart/form-data, please update the plugin");

        byte[]? plateBytes = null, portrait = null;
        try
        {
            var reader = new MultipartReader(boundary, request.Body);
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                    continue;
                switch (HeaderUtilities.RemoveQuotes(disposition.Name).Value)
                {
                    case "plate":
                        if (section.ContentType != AdventurePlateUpload.ContentType)
                            return ApiResults.Error(415, "Plate must be sent as MessagePack, please update the plugin");
                        plateBytes = await EncounterEndpoints.ReadBodyAsync(section.Body, MaxPlateBytes, ct);
                        if (plateBytes is null)
                            return ApiResults.Error(413, "Plate is too large");
                        break;
                    case "portrait":
                        if (section.ContentType != AdventurePlateUpload.PortraitContentType)
                            return ApiResults.Error(415, "Portrait must be sent as WebP, please update the plugin");
                        portrait = await EncounterEndpoints.ReadBodyAsync(section.Body, MaxPortraitBytes, ct);
                        if (portrait is null)
                            return ApiResults.Error(413, $"Portrait is larger than the {MaxPortraitBytes / (1024 * 1024)} MB limit");
                        break;
                }
            }
        }
        catch (InvalidDataException)
        {
            return ApiResults.Error(400, "Body is not a valid multipart form");
        }
        // Kestrel enforcing the endpoint's RequestSizeLimit while the reader looks for the next boundary
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return ApiResults.Error(413, "Plate upload is too large");
        }

        if (plateBytes is null || portrait is null)
            return ApiResults.Error(400, "Plate upload needs both a plate and a portrait");
        if (!IsWebp(portrait))
            return ApiResults.Error(400, "Portrait is not a WebP image");

        AdventurePlateUpload plate;
        try
        {
            plate = MessagePackSerializer.Deserialize<AdventurePlateUpload>(plateBytes, AdventurePlateUpload.SerializerOptions, ct);
        }
        catch (MessagePackSerializationException)
        {
            return ApiResults.Error(400, "Body is not a valid plate upload");
        }
        if (plate.FormatVersion != AdventurePlateUpload.CurrentFormatVersion)
            return ApiResults.Error(400, $"Unsupported plate format {plate.FormatVersion}, please update the plugin");

        // A clock running ahead only moves the capture to now, it must not keep later uploads out
        var now = DateTime.UtcNow;
        if (plate.CapturedAtMs <= 0 || plate.CapturedAtMs > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            return ApiResults.Error(400, "Plate has an invalid capture time");
        var capturedAt = DateTimeOffset.FromUnixTimeMilliseconds(plate.CapturedAtMs).UtcDateTime;
        if (capturedAt > now)
            capturedAt = now;

        var character = await EncounterEndpoints.FindUploaderCharacterAsync(db, userId, plate.Character.Name, plate.Character.HomeWorld, gameData, ct);
        if (character is null)
            return ApiResults.Error(422, $"{plate.Character.Name} is not one of your registered characters, enroll your characters before uploading your plate");

        var existing = await db.AdventurePlates.FirstOrDefaultAsync(p => p.CharacterId == character.Id, ct);
        if (existing is not null && existing.CapturedAt > capturedAt)
            return Results.NoContent();
        var inserting = existing is null;
        if (existing is null)
        {
            existing = new AdventurePlate { CharacterId = character.Id };
            db.AdventurePlates.Add(existing);
        }
        existing.UserId = userId;
        existing.Payload = plateBytes;
        existing.Portrait = portrait;
        existing.CapturedAt = capturedAt;
        existing.UploadedAt = now;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        // Lost the race against a concurrent upload for the same character, the unique index caught it and that plate stands
        catch (DbUpdateException) when (inserting)
        {
        }
        return Results.NoContent();
    }

    // RIFF container with a WEBP form type
    private static bool IsWebp(ReadOnlySpan<byte> image) =>
        image.Length >= 12 && image[..4].SequenceEqual("RIFF"u8) && image[8..12].SequenceEqual("WEBP"u8);
}
