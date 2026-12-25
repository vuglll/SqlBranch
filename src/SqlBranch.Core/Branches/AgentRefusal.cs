namespace SqlBranch.Core.Branches;

/// <summary>Why the setup of an agent branch did not hand out a branch (design D3 of add-mcp-server).</summary>
internal enum AgentRefusalCause
{
    /// <summary>The pool ignores file modes, or the probe did not clearly say that it honours them.</summary>
    PoolIgnoresModes,

    /// <summary>The image's files cannot be attached read only here: they need a version upgrade, or there is no log.</summary>
    ImageFiles,

    /// <summary>The image gives others owner-like access; <see cref="AgentRefusal.Findings"/> says what.</summary>
    ImageAccess,

    /// <summary>The image does not let the new user connect.</summary>
    ConnectDenied,

    /// <summary>The setup failed or lost the database before it was opened.</summary>
    Interrupted,
}

internal enum AgentFindingKind
{
    /// <summary>A user of the image has the SID of a login on this engine that is not <c>sysadmin</c>.</summary>
    UserOfLogin,

    /// <summary>The database is not owned by <c>sa</c>.</summary>
    Owner,

    GuestRole,

    GuestPermission,

    PublicPermission,
}

/// <param name="Kind">What was found.</param>
/// <param name="Name">The user, role or permission.</param>
/// <param name="Login">The login, for <see cref="AgentFindingKind.UserOfLogin"/>.</param>
internal sealed record AgentFinding(AgentFindingKind Kind, string Name, string? Login = null)
{
    public override string ToString() => Kind switch
    {
        AgentFindingKind.UserOfLogin => $"the user '{Name}' of the login '{Login}'",
        AgentFindingKind.Owner => "an owner that is not sa",
        AgentFindingKind.GuestRole => $"guest in the role '{Name}'",
        AgentFindingKind.GuestPermission => $"guest with the permission {Name}",
        _ => $"public with the permission {Name}",
    };
}

internal sealed record AgentRefusal(AgentRefusalCause Cause, IReadOnlyList<AgentFinding> Findings);
