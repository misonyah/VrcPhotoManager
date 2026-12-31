using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using VrcPhotoManager.Services.Control;

namespace VrcPhotoManager.Mcp;

/// <summary>The MCP tool surface - thin pass-throughs to the running app (MainViewModel.Control).
/// Each returns the app's JSON answer as text; an app-side refusal (bad value, ambiguous name,
/// app not open) comes back as a tool error with the app's own message.</summary>
[McpServerToolType]
public sealed class PhotoTools(ControlPipeClient client)
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(60);

    private async Task<string> CallAsync(string method, object? @params, TimeSpan? replyTimeout, CancellationToken cancel)
    {
        var response = await client.SendAsync(method, @params, ConnectTimeout, replyTimeout, cancel);
        if (!response.Ok) throw new McpException(response.Error ?? "VrcPhotoManager reported an error.");
        return response.Result is JsonElement result ? result.GetRawText() : "{}";
    }

    [McpServerTool(Name = "get_view", ReadOnly = true)]
    [Description("What the VrcPhotoManager window shows right now: total photos, how many the current filters show, how many are selected, the sort, every filter's value, and whether VRCDN is logged in or busy. Call this first. Works only while the app is open.")]
    public Task<string> GetView(CancellationToken cancel) => CallAsync("get_view", null, ReplyTimeout, cancel);

    [McpServerTool(Name = "find_photos", ReadOnly = true)]
    [Description("Count photos matching criteria, without changing anything. Returns matched_shown (among photos the current filters show), matched_outside_filter (match, but hidden by the current filters), and up to 20 samples (file, date, world, faces, people in world, players, rating, whether it was set by hand, the scanner's unsafe_score from 0 to 1, sharing decision, blocked_reason if it may not be shared, upload status, selected). A \"group photo\" is faces_min: 2; people_in_world_min counts everyone in the instance, not who is in frame.")]
    public Task<string> FindPhotos(
        [Description("All optional, combined with AND. Omit to count everything shown.")] PhotoCriteria? criteria = null,
        CancellationToken cancel = default) =>
        CallAsync("find_photos", new { criteria }, ReplyTimeout, cancel);

    [McpServerTool(Name = "list_options", ReadOnly = true)]
    [Description("Valid values for a filter or criterion, so you can use exact spellings: kind = rating, status, uploaded_as, avatar, library, faces, people_in_world, or players (a name search; pass query).")]
    public Task<string> ListOptions(
        [Description("rating, status, uploaded_as, avatar, library, faces, people_in_world or players.")] string kind,
        [Description("For kind=players: part of a name. Matches old names and stylized spellings too.")] string? query = null,
        CancellationToken cancel = default) =>
        CallAsync("list_options", new { kind, query }, ReplyTimeout, cancel);

    [McpServerTool(Name = "select_photos", Destructive = false)]
    [Description("Change the selection in the app - the same as clicking photos; the user sees it live (gold borders, and a toast). Acts ONLY on photos the current filters show; if matches are hidden by the filters, the reply says how many - widen the filters with set_filters first when the user means all of them. Needs at least one criterion; use deselect_all to clear. A player name must resolve to exactly one person: on an ambiguous name, ask the user which one.")]
    public Task<string> SelectPhotos(
        [Description("Which photos. Same fields as find_photos. \"Group photos\" = faces_min: 2.")] PhotoCriteria criteria,
        [Description("add (default): select matches, keep the rest. replace: the selection becomes exactly the matches. remove: deselect matches.")] string mode = "add",
        CancellationToken cancel = default) =>
        CallAsync("select_photos", new { criteria, mode }, ReplyTimeout, cancel);

    [McpServerTool(Name = "deselect_all", Destructive = false)]
    [Description("Deselect every photo, like the app's Deselect button.")]
    public Task<string> DeselectAll(CancellationToken cancel) => CallAsync("deselect_all", null, ReplyTimeout, cancel);

    [McpServerTool(Name = "set_filters")]
    [Description("Change the app's visible filters (the user sees them change). Omitted filters stay as they are; clear: true resets all first. Values must be the app's own dropdown values (see list_options). If the change would hide - and so deselect - selected photos, it is NOT applied and the reply says how many; ask the user, then repeat with allow_deselect: true. Use selected_only: true to show just the selection, e.g. after select_photos.")]
    public Task<string> SetFilters(
        [Description("Reset every filter to \"show everything\" before applying the others.")] bool clear = false,
        [Description("Apply even if selected photos would be hidden and deselected. Only after the user agreed.")] bool allow_deselect = false,
        [Description("All, general, sensitive, questionable, explicit, (none).")] string? rating = null,
        [Description("All, NotUploaded, Uploading, Uploaded, Failed, Blocked (may not be shared), or \"Blocked, on VRCDN\" (may not be shared but already uploaded).")] string? status = null,
        [Description("Which crop a photo was uploaded with; see list_options kind=uploaded_as.")] string? uploaded_as = null,
        [Description("Avatar base; see list_options kind=avatar. \"Any\" = no filter.")] string? avatar = null,
        [Description("Library name, or \"All Libraries\".")] string? library = null,
        [Description("Replaces the player filter: these must all be in the photo. Pass [] (with players_excluded) to clear it.")] string[]? players_required = null,
        [Description("Replaces the player filter's exclusions: none of these may be in the photo.")] string[]? players_excluded = null,
        [Description("Required players must have a confirmed face tag.")] bool? tagged_only = null,
        [Description("Only photos you took.")] bool? own_only = null,
        [Description("Detected faces: Any, 0, 1+, 2+, 3+, 4+, 5+. Group photos = 2+.")] string? faces = null,
        [Description("People VRCX recorded in the instance: Any, or 1+ .. 10+.")] string? people_in_world = null,
        [Description("Face-match suggestion confidence floor, 0 (off) to 0.5. Not a percentage: most matches score about 0.10-0.22.")] double? min_suggestion_confidence = null,
        [Description("Show only selected photos.")] bool? selected_only = null,
        CancellationToken cancel = default) =>
        CallAsync("set_filters", new
        {
            clear, allow_deselect, rating, status, uploaded_as, avatar, library, players_required, players_excluded,
            tagged_only, own_only, faces, people_in_world, min_suggestion_confidence, selected_only,
        }, ReplyTimeout, cancel);

    [McpServerTool(Name = "rate_selected", Destructive = true)]
    [Description("Set the content rating of the selected photos, as the user's own rating (at most 500 at a time). Two steps: call WITHOUT confirm for a preview and show it to the user; call with confirm: true only after they agree. Can only keep or tighten what may be shared: a photo held back by its rating (questionable, explicit or unrated) is refused a safe rating here, and only the user can give it one, in the app.")]
    public Task<string> RateSelected(
        [Description("general, sensitive, questionable or explicit. The last two block sharing.")] string rating,
        [Description("false (default) = preview only. true = set the ratings, after the user agreed to the preview.")] bool confirm = false,
        CancellationToken cancel = default) =>
        CallAsync("rate_selected", new { rating, confirm }, ReplyTimeout, cancel);

    [McpServerTool(Name = "never_share_selected", Destructive = true)]
    [Description("Mark the selected photos \"Never share\": they can't be uploaded to VRCDN or put in the gallery, whatever their rating (at most 500 at a time). Two steps: call WITHOUT confirm for a preview and show it to the user; call with confirm: true only after they agree. Doesn't take down photos already on VRCDN. Only the user can undo it, in the app (right-click > Sharing).")]
    public Task<string> NeverShareSelected(
        [Description("false (default) = preview only. true = mark them, after the user agreed to the preview.")] bool confirm = false,
        CancellationToken cancel = default) =>
        CallAsync("never_share_selected", new { confirm }, ReplyTimeout, cancel);

    [McpServerTool(Name = "upload_selected", Destructive = true, OpenWorld = true)]
    [Description("Upload the selected photos to the user's VRCDN storage - the app's own Upload Selected, with each photo's crop and the re-upload replacement of older copies. Two steps: call WITHOUT confirm first to get a preview (how many upload, how many replace an existing VRCDN copy, how many are blocked and why, crops, format, quota) and show it to the user; call with confirm: true only after the user agrees. A confirmed call waits until the upload finishes and returns uploaded/failed counts. Blocked photos (rated questionable or explicit, unrated, or marked Never share) are never uploaded, and no tool can unblock them: tell the user to use Review Ratings in the app.")]
    public Task<string> UploadSelected(
        [Description("false (default) = preview only. true = actually upload, after the user agreed to the preview.")] bool confirm = false,
        CancellationToken cancel = default) =>
        CallAsync("upload_selected", new { confirm }, confirm ? null : ReplyTimeout, cancel);

    [McpServerTool(Name = "update_gallery", Destructive = true, OpenWorld = true)]
    [Description("Publish the user's gallery world again: rooms, photos and signs, the same as the app's Update gallery button. Asks nothing in the window. Call WITHOUT confirm for a preview (photos, added, removed); confirm: true publishes, when the user asked for an update or agreed to the preview. Can take minutes when there are new photos.")]
    public Task<string> UpdateGallery(
        [Description("false (default) = preview only. true = publish.")] bool confirm = false,
        CancellationToken cancel = default) =>
        CallAsync("update_gallery", new { confirm }, confirm ? null : ReplyTimeout, cancel);

    [McpServerTool(Name = "gallery_profiles", Destructive = true, OpenWorld = true)]
    [Description("The galleries of the user's VRChat world: sets of photos the instance master switches between. Lists them or changes one. Changes reach the world with update_gallery. A new gallery is not public until action show; then anyone can see its name and photos, so only on the user's request. A photo nobody chose a gallery for is in the main gallery.")]
    public Task<string> GalleryProfiles(
        [Description("list (default), add (name), rename (gallery, name), up, down (order in the world), default (new instances start with it), hide (not in the world, photos and name), show (make it public), delete (needs confirm), make_room (once, for a gallery set up before there could be several: creates addresses on GitHub, needs confirm, and the world must be uploaded afterwards).")] string action = "list",
        [Description("The gallery to change, by name.")] string? gallery = null,
        [Description("The new name, for add and rename: at most 40 characters.")] string? name = null,
        [Description("For delete and make_room: false (default) only tells what would happen. true = do it, when the user agreed.")] bool confirm = false,
        CancellationToken cancel = default) =>
        CallAsync("gallery_profiles", new { action, gallery, name, confirm }, action == "make_room" && confirm ? null : ReplyTimeout, cancel);

    [McpServerTool(Name = "put_in_gallery", Destructive = true)]
    [Description("Put photos in one of the world's galleries or take them out. A photo can be in several. Without files it acts on the selected photos. Call WITHOUT confirm for a preview; confirm: true when the user asked for it. The files stay on this PC and on VRCDN; photos that are not uploaded show up once they are.")]
    public Task<string> PutInGallery(
        [Description("The gallery's name.")] string gallery,
        [Description("add (default), move (into this gallery only) or remove (from this gallery).")] string action = "add",
        [Description("File names without folder. Leave out for the selected photos.")] string[]? files = null,
        [Description("false (default) = preview only. true = do it.")] bool confirm = false,
        CancellationToken cancel = default) =>
        CallAsync("put_in_gallery", new { gallery, action, files, confirm }, ReplyTimeout, cancel);

    [McpServerTool(Name = "credit_photos", Destructive = true)]
    [Description("Set who took photos whose photographer is unknown, by file name. Photos with a recorded author, the user's own photos and credits set by hand are left alone and counted as already_known. Call WITHOUT confirm for a preview; confirm: true saves, when the user agreed or gave a rule that covers these photos. The gallery shows it after update_gallery.")]
    public Task<string> CreditPhotos(
        [Description("File names without folder, 1 to 500.")] string[] files,
        [Description("The photographer's display name.")] string photographer,
        [Description("false (default) = preview only. true = save.")] bool confirm = false,
        CancellationToken cancel = default) =>
        CallAsync("credit_photos", new { files, photographer, confirm }, ReplyTimeout, cancel);

    [McpServerTool(Name = "list_spare_copies", ReadOnly = true, OpenWorld = true)]
    [Description("Photos that are on the user's VRCDN more than once: files no photo in the app uses although another copy of the same photo is there. They only take storage. Changes nothing; deleting them is up to the user.")]
    public Task<string> ListSpareCopies(CancellationToken cancel = default) =>
        CallAsync("list_spare_copies", new { }, ReplyTimeout, cancel);

    [McpServerTool(Name = "turn_photos", Destructive = true)]
    [Description("Turn photos that are upside down by 180 degrees, by file name: the PNG on this PC is rewritten without loss and the original goes to the Recycle Bin. Photos that are on VRCDN become selected; upload_selected then replaces them there, and update_gallery shows them. Call WITHOUT confirm for a preview; confirm: true only when the user asked for these photos to be turned.")]
    public Task<string> TurnPhotos(
        [Description("File names without folder, 1 to 20.")] string[] files,
        [Description("false (default) = preview only. true = turn them.")] bool confirm = false,
        CancellationToken cancel = default) =>
        CallAsync("turn_photos", new { files, confirm }, confirm ? null : ReplyTimeout, cancel);
}
