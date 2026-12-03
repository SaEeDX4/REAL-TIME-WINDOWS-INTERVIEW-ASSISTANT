using InterviewAssistant.Backend.Data;
using InterviewAssistant.Backend.Services;
using Microsoft.EntityFrameworkCore;

namespace InterviewAssistant.Backend.Auth;

/// <summary>
/// <see cref="IIdentityAdmin"/> against the backend's OWN auth tables (self-hosted auth): deleting a user removes
/// the AuthUser row, and refresh tokens / one-time codes cascade with it. Registered instead of
/// <see cref="SupabaseIdentityAdmin"/> only when Auth:SelfHosted:LocalIdentityAdmin is set — until then the
/// Supabase implementation stays in place, untouched.
/// </summary>
public sealed class LocalIdentityAdmin(AppDbContext db, ILogger<LocalIdentityAdmin> log) : IIdentityAdmin
{
    public bool Configured => true;

    public async Task<bool> DeleteUserAsync(Guid userId, CancellationToken ct)
    {
        try
        {
            var user = await db.AuthUsers.FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user == null) return true; // already gone = deleted
            db.AuthUsers.Remove(user);
            await db.SaveChangesAsync(ct);
            log.LogInformation("Self-hosted sign-in identity of user {UserId} deleted locally", userId);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning("Local sign-in identity deletion for user {UserId} failed: {Error}", userId, ex.GetType().Name);
            return false;
        }
    }
}
