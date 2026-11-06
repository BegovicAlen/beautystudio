namespace BeautyStudio.Api.Domain;

public static class RoleNames
{
    public const string Admin = nameof(UserRole.Admin);
    public const string Owner = nameof(UserRole.Owner);
    public const string Client = nameof(UserRole.Client);
    public const string Staff = Admin + "," + Owner;
}
