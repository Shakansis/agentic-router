using AgenticRouter.Api.Configuration;
using AgenticRouter.Api.Contracts;
using AgenticRouter.Api.Execution;
using AgenticRouter.Api.Platform;

namespace AgenticRouter.Api.WorkspaceProfiles;

public interface IWorkspaceProfileService
{
  Task InitializeAsync(
    CancellationToken cancellationToken
  );

  Task<WorkspaceProfilesResponse> GetAllAsync(
    CancellationToken cancellationToken
  );

  Task<WorkspaceProfileData?> GetActiveDataAsync(
    CancellationToken cancellationToken
  );

  Task<WorkspaceProfileData> ResolveTargetAsync(string workspaceId, CancellationToken cancellationToken);

  Task<WorkspaceProfileView> CreateAsync(
    string name,
    string path,
    CancellationToken cancellationToken
  );

  Task<WorkspaceProfileView> RenameAsync(
    string id,
    string name,
    CancellationToken cancellationToken
  );

  Task<WorkspaceProfileView> ActivateAsync(
    string id,
    CancellationToken cancellationToken
  );

  Task RemoveAsync(
    string id,
    CancellationToken cancellationToken
  );

  Task<WorkspaceProfileView> SetHistoryEnabledAsync(
    string id,
    bool enabled,
    CancellationToken cancellationToken
  );

  Task<WorkspaceProfileView> SetKnowledgeAsync(
    string id,
    bool enabled,
    string? providerId,
    IReadOnlyList<string>? libraryIds,
    CancellationToken cancellationToken
  );

  Task UpdateProjectProfileAsync(
    ProjectProfile profile,
    CancellationToken cancellationToken
  );

  Task UpdateValidationProfileAsync(
    ValidationProfileSettings? profile,
    CancellationToken cancellationToken
  );

  Task UpdateDefaultModelAsync(
    string model,
    CancellationToken cancellationToken
  );

  Task<bool> HasProcessPermissionAsync(
    string executable,
    IReadOnlyList<string> arguments,
    string workingDirectory,
    CancellationToken cancellationToken
  );

  Task<WorkspaceProfileView> GrantProcessPermissionAsync(
    string executable,
    IReadOnlyList<string> arguments,
    string workingDirectory,
    CancellationToken cancellationToken
  );

  Task<WorkspaceProfileView> RevokeProcessPermissionAsync(
    string workspaceId,
    string permissionId,
    CancellationToken cancellationToken
  );
}

public sealed class WorkspaceProfileService : IWorkspaceProfileService
{
  private readonly IWorkspaceProfileStore _store;
  private readonly ISettingsStore _settings;
  private readonly IExecutionSessionStore _executionSessions;
  private readonly IApprovalCoordinator _approvals;
  private readonly IRecoveryDecisionCoordinator _recoveryDecisions;
  private readonly IWorkspaceExecutionContextAccessor _executionContext;
  private readonly SemaphoreSlim _gate = new(
    1,
    1
  );

  public WorkspaceProfileService(
    IWorkspaceProfileStore store,
    ISettingsStore settings,
    IExecutionSessionStore executionSessions,
    IApprovalCoordinator approvals,
    IRecoveryDecisionCoordinator recoveryDecisions,
    IWorkspaceExecutionContextAccessor executionContext
  )
  {
    _store = store;
    _settings = settings;
    _executionSessions = executionSessions;
    _approvals = approvals;
    _recoveryDecisions = recoveryDecisions;
    _executionContext = executionContext;
  }

  public async Task InitializeAsync(
    CancellationToken cancellationToken
  )
  {
    var document = await _store.ReadAsync(
      cancellationToken
    );

    if (document.Profiles.Count > 0)
    {
      return;
    }

    var settings = await _settings.GetAsync(
      cancellationToken
    );

    if (string.IsNullOrWhiteSpace(
      settings.TrustedWorkspacePath
    ))
    {
      return;
    }

    var validation = WorkspacePathValidator.Inspect(
      settings.TrustedWorkspacePath
    );

    if (!validation.Valid || validation.Path is null)
    {
      throw new WorkspaceProfileException(
        "workspace-migration-failed",
        "workspace-migration",
        validation.Diagnostic
          ?? "The existing trusted workspace could not be migrated.",
        true
      );
    }

    var now = DateTimeOffset.UtcNow;
    var profile = new WorkspaceProfileData
    {
      Id = Guid.NewGuid().ToString(
        "N"
      ),
      Name = Path.GetFileName(
        validation.Path
      ),
      Path = validation.Path,
      Active = true,
      HistoryEnabled = false,
      CreatedAt = now,
      LastOpenedAt = now,
      DefaultModel = settings.DefaultModel,
      ValidationProfile = settings.ValidationProfile
    };
    await _store.WriteAsync(
      new WorkspaceProfileDocument
      {
        Profiles =
        [
          profile
        ]
      },
      cancellationToken
    );
  }

  public async Task<WorkspaceProfilesResponse> GetAllAsync(
    CancellationToken cancellationToken
  )
  {
    await InitializeAsync(
      cancellationToken
    );
    var document = await _store.ReadAsync(
      cancellationToken
    );
    var profiles = document.Profiles.Select(
      ToView
    ).ToArray();
    return new WorkspaceProfilesResponse(
      document.SchemaVersion,
      profiles,
      profiles.SingleOrDefault(
        profile => profile.Active
      )?.Id
    );
  }

  public async Task<WorkspaceProfileData?> GetActiveDataAsync(
    CancellationToken cancellationToken
  )
  {
    var scoped = _executionContext.Current;
    if (scoped is not null)
    {
      return await ResolveTargetAsync(scoped.Id, cancellationToken);
    }
    await InitializeAsync(
      cancellationToken
    );
    return (
      await _store.ReadAsync(
        cancellationToken
      )
    ).Profiles.SingleOrDefault(
      profile => profile.Active
    );
  }

  public async Task<WorkspaceProfileData> ResolveTargetAsync(string workspaceId, CancellationToken cancellationToken)
  {
    if (string.IsNullOrWhiteSpace(workspaceId))
      throw new WorkspaceProfileException("workspace-id-required", "workspace-target", "An explicit workspaceId is required.", false);
    var scoped = _executionContext.Current;
    if (scoped is not null && scoped.Id != workspaceId)
      throw new WorkspaceProfileException("workspace-mismatch", "workspace-target", "The requested project differs from the bound workspace.", false);
    var profile = scoped is { Transient: true } ? scoped : Find(await _store.ReadAsync(cancellationToken), workspaceId);
    var canonical = RequirePath(profile.Path);
    if (scoped is not null && !string.Equals(canonical, scoped.Path, FileSystemPathSemantics.Comparison))
      throw new WorkspaceProfileException("workspace-mismatch", "workspace-target", "The bound workspace path has changed.", false);
    return profile;
  }

  public async Task<WorkspaceProfileView> CreateAsync(
    string name,
    string path,
    CancellationToken cancellationToken
  )
  {
    var canonical = RequirePath(
      path
    );
    var displayName = RequireName(
      name
    );
    await _gate.WaitAsync(
      cancellationToken
    );

    try
    {
      var document = await _store.ReadAsync(
        cancellationToken
      );
      EnsureUnique(
        document,
        canonical,
        null
      );
      var now = DateTimeOffset.UtcNow;
      var profile = new WorkspaceProfileData
      {
        Id = Guid.NewGuid().ToString(
          "N"
        ),
        Name = displayName,
        Path = canonical,
        Active = document.Profiles.Count == 0,
        HistoryEnabled = false,
        CreatedAt = now,
        LastOpenedAt = now
      };
      await _store.WriteAsync(
        document with
        {
          Profiles = document.Profiles.Append(
            profile
          ).ToArray()
        },
        cancellationToken
      );
      if (profile.Active)
      {
        var settings = await _settings.GetAsync(
          cancellationToken
        );
        await _settings.SaveAsync(
          settings with
          {
            TrustedWorkspacePath = profile.Path,
            ValidationProfile = profile.ValidationProfile
          },
          cancellationToken
        );
        _approvals.InvalidateAll();
        _recoveryDecisions.InvalidateAll();
      }

      return ToView(
        profile
      );
    }
    finally
    {
      _gate.Release();
    }
  }

  public Task<WorkspaceProfileView> RenameAsync(
    string id,
    string name,
    CancellationToken cancellationToken
  )
  {
    var displayName = RequireName(
      name
    );
    return UpdateAsync(
      id,
      profile => profile with
      {
        Name = displayName
      },
      cancellationToken
    );
  }

  public async Task<WorkspaceProfileView> ActivateAsync(
    string id,
    CancellationToken cancellationToken
  )
  {
    if (_executionSessions.HasActiveSession())
    {
      throw new WorkspaceProfileException(
        "workspace-activation-blocked",
        "workspace-activation",
        "Finish or cancel the active Execute session before switching workspaces.",
        true
      );
    }

    await _gate.WaitAsync(
      cancellationToken
    );

    try
    {
      var document = await _store.ReadAsync(
        cancellationToken
      );
      var selected = Find(
        document,
        id
      );
      var canonical = RequirePath(
        selected.Path
      );
      var now = DateTimeOffset.UtcNow;
      var profiles = document.Profiles.Select(
        profile => profile with
        {
          Active = string.Equals(
            profile.Id,
            id,
            StringComparison.Ordinal
          ),
          LastOpenedAt = string.Equals(
            profile.Id,
            id,
            StringComparison.Ordinal
          )
            ? now
            : profile.LastOpenedAt,
          Path = string.Equals(
            profile.Id,
            id,
            StringComparison.Ordinal
          )
            ? canonical
            : profile.Path
        }
      ).ToArray();
      var active = profiles.Single(
        profile => profile.Active
      );
      var settings = await _settings.GetAsync(
        cancellationToken
      );
      var save = await _settings.SaveAsync(
        active.ApplyTo(settings),
        cancellationToken
      );

      if (!save.IsValid)
      {
        throw new WorkspaceProfileException(
          "workspace-profile-unavailable",
          "workspace-activation",
          "Workspace preferences could not be activated.",
          true
        );
      }

      await _store.WriteAsync(
        document with
        {
          Profiles = profiles
        },
        cancellationToken
      );
      _approvals.InvalidateAll();
      _recoveryDecisions.InvalidateAll();
      return ToView(
        active
      );
    }
    finally
    {
      _gate.Release();
    }
  }

  public async Task RemoveAsync(
    string id,
    CancellationToken cancellationToken
  )
  {
    if (_executionSessions.HasActiveSession())
    {
      throw new WorkspaceProfileException(
        "workspace-activation-blocked",
        "workspace-removal",
        "Finish or cancel the active Execute session before removing a workspace profile.",
        true
      );
    }

    await _gate.WaitAsync(
      cancellationToken
    );

    try
    {
      var document = await _store.ReadAsync(
        cancellationToken
      );
      var removed = Find(
        document,
        id
      );
      var remaining = document.Profiles.Where(
        profile => !string.Equals(
          profile.Id,
          id,
          StringComparison.Ordinal
        )
      ).ToArray();

      if (removed.Active && remaining.Length > 0)
      {
        remaining[0] = remaining[0] with
        {
          Active = true,
          LastOpenedAt = DateTimeOffset.UtcNow
        };
      }

      var sessionRoot = Path.Combine(
        _store.DataDirectory,
        "workspaces",
        id
      );

      if (Directory.Exists(
        sessionRoot
      ))
      {
        Directory.Delete(
          sessionRoot,
          true
        );
      }

      await _store.WriteAsync(
        document with
        {
          Profiles = remaining
        },
        cancellationToken
      );
      var settings = await _settings.GetAsync(
        cancellationToken
      );
      var newActive = remaining.SingleOrDefault(
        profile => profile.Active
      );
      await _settings.SaveAsync(
        settings with
        {
          TrustedWorkspacePath = newActive?.Path,
          ValidationProfile = newActive?.ValidationProfile,
          DefaultModel = newActive?.DefaultModel
            ?? settings.DefaultModel
        },
        cancellationToken
      );
      _approvals.InvalidateAll();
      _recoveryDecisions.InvalidateAll();
    }
    finally
    {
      _gate.Release();
    }
  }

  public Task<WorkspaceProfileView> SetHistoryEnabledAsync(
    string id,
    bool enabled,
    CancellationToken cancellationToken
  )
  {
    return UpdateAsync(
      id,
      profile => profile with
      {
        HistoryEnabled = enabled
      },
      cancellationToken
    );
  }

  public Task<WorkspaceProfileView> SetKnowledgeAsync(
    string id,
    bool enabled,
    string? providerId,
    IReadOnlyList<string>? libraryIds,
    CancellationToken cancellationToken
  )
  {
    var normalizedProvider = providerId?.Trim();
    var normalizedLibraries = libraryIds?.Where(
      id => !string.IsNullOrWhiteSpace(id)
    ).Select(id => id.Trim())
      .Distinct(StringComparer.Ordinal)
      .ToArray();
    if (
      normalizedLibraries is { Length: > 20 }
      || normalizedLibraries?.Any(
        library => library.Length > 200
          || library.Any(character => char.IsControl(character))
      ) == true
    )
    {
      throw new WorkspaceProfileException(
        "workspace-knowledge-invalid",
        "workspace-knowledge-settings",
        "Select at most 20 valid knowledge libraries.",
        false
      );
    }
    return UpdateAsync(
      id,
      profile =>
      {
        var effectiveProvider = normalizedProvider ?? profile.Knowledge.ProviderId;
        var effectiveLibraries = normalizedLibraries ?? profile.Knowledge.LibraryIds;
        if (
          enabled
          && (
            string.IsNullOrWhiteSpace(effectiveProvider)
            || effectiveLibraries.Count == 0
          )
        )
        {
          throw new WorkspaceProfileException(
            "workspace-knowledge-incomplete",
            "workspace-knowledge-settings",
            "Enabled project knowledge requires a provider and at least one selected library.",
            false
          );
        }

        return profile with
        {
          Knowledge = new ProjectKnowledgeSettings
          {
            Enabled = enabled,
            ProviderId = effectiveProvider,
            LibraryIds = effectiveLibraries
          }
        };
      },
      cancellationToken
    );
  }

  public async Task UpdateProjectProfileAsync(
    ProjectProfile profile,
    CancellationToken cancellationToken
  )
  {
    var active = await GetActiveDataAsync(
      cancellationToken
    );

    if (active is not null)
    {
      if (active.Transient && _executionContext.TryUpdate(
        active.Id,
        current => current with { ProjectProfile = profile }
      ))
      {
        return;
      }
      await UpdateAsync(
        active.Id,
        current => current with
        {
          ProjectProfile = profile
        },
        cancellationToken
      );
    }
  }

  public async Task UpdateValidationProfileAsync(
    ValidationProfileSettings? profile,
    CancellationToken cancellationToken
  )
  {
    var active = await GetActiveDataAsync(
      cancellationToken
    );

    if (active is not null)
    {
      await UpdateAsync(
        active.Id,
        current => current with
        {
          ValidationProfile = profile
        },
        cancellationToken
      );
    }
  }

  public async Task UpdateDefaultModelAsync(
    string model,
    CancellationToken cancellationToken
  )
  {
    var active = await GetActiveDataAsync(
      cancellationToken
    );

    if (active is not null)
    {
      await UpdateAsync(
        active.Id,
        current => current with
        {
          DefaultModel = model
        },
        cancellationToken
      );
    }
  }

  public async Task<bool> HasProcessPermissionAsync(
    string executable,
    IReadOnlyList<string> arguments,
    string workingDirectory,
    CancellationToken cancellationToken
  )
  {
    var active = await GetActiveDataAsync(
      cancellationToken
    );
    if (active is null)
    {
      return false;
    }

    var relativeWorkingDirectory = WorkspaceProcessPermissionIdentity.NormalizeWorkingDirectory(
      active.Path,
      workingDirectory
    );
    return active.ProcessPermissions.Any(
      permission => WorkspaceProcessPermissionIdentity.Matches(
        permission,
        executable,
        arguments,
        relativeWorkingDirectory
      )
    );
  }

  public async Task<WorkspaceProfileView> GrantProcessPermissionAsync(
    string executable,
    IReadOnlyList<string> arguments,
    string workingDirectory,
    CancellationToken cancellationToken
  )
  {
    var active = await GetActiveDataAsync(
      cancellationToken
    ) ?? throw new WorkspaceProfileException(
      "workspace-not-configured",
      "process-permission",
      "No active workspace is configured.",
      false
    );
    var normalizedExecutable = WorkspaceProcessPermissionIdentity.NormalizeExecutable(
      executable
    );
    var relativeWorkingDirectory = WorkspaceProcessPermissionIdentity.NormalizeWorkingDirectory(
      active.Path,
      workingDirectory
    );
    if (
      string.IsNullOrWhiteSpace(
        normalizedExecutable
      )
      || arguments.Count > 100
      || arguments.Any(
        argument => argument.Length > 2_048
          || argument.Any(
            char.IsControl
          )
      )
    )
    {
      throw new WorkspaceProfileException(
        "process-permission-invalid",
        "process-permission",
        "The exact process permission is invalid.",
        false
      );
    }

    return await UpdateAsync(
      active.Id,
      profile =>
      {
        if (profile.ProcessPermissions.Any(
          permission => WorkspaceProcessPermissionIdentity.Matches(
            permission,
            executable,
            arguments,
            relativeWorkingDirectory
          )
        ))
        {
          return profile;
        }
        if (profile.ProcessPermissions.Count >= 100)
        {
          throw new WorkspaceProfileException(
            "process-permission-limit",
            "process-permission",
            "The workspace already has the maximum number of persistent process permissions.",
            false
          );
        }

        return profile with
        {
          ProcessPermissions = profile.ProcessPermissions.Append(
            new WorkspaceProcessPermissionData
            {
              Id = Guid.NewGuid().ToString(
                "N"
              ),
              Executable = normalizedExecutable,
              ArgumentsDigest = WorkspaceProcessPermissionIdentity.ComputeArgumentsDigest(
                arguments
              ),
              ArgumentCount = arguments.Count,
              WorkingDirectory = relativeWorkingDirectory,
              CreatedAt = DateTimeOffset.UtcNow
            }
          ).ToArray()
        };
      },
      cancellationToken
    );
  }

  public Task<WorkspaceProfileView> RevokeProcessPermissionAsync(
    string workspaceId,
    string permissionId,
    CancellationToken cancellationToken
  )
  {
    return UpdateAsync(
      workspaceId,
      profile =>
      {
        if (!profile.ProcessPermissions.Any(
          permission => string.Equals(
            permission.Id,
            permissionId,
            StringComparison.Ordinal
          )
        ))
        {
          throw new WorkspaceProfileException(
            "process-permission-not-found",
            "process-permission",
            "The workspace process permission was not found.",
            false
          );
        }

        return profile with
        {
          ProcessPermissions = profile.ProcessPermissions.Where(
            permission => !string.Equals(
              permission.Id,
              permissionId,
              StringComparison.Ordinal
            )
          ).ToArray()
        };
      },
      cancellationToken
    );
  }

  private async Task<WorkspaceProfileView> UpdateAsync(
    string id,
    Func<WorkspaceProfileData, WorkspaceProfileData> update,
    CancellationToken cancellationToken
  )
  {
    await _gate.WaitAsync(
      cancellationToken
    );

    try
    {
      var document = await _store.ReadAsync(
        cancellationToken
      );
      var current = Find(
        document,
        id
      );
      var updated = update(
        current
      );
      await _store.WriteAsync(
        document with
        {
          Profiles = document.Profiles.Select(
            profile => string.Equals(
              profile.Id,
              id,
              StringComparison.Ordinal
            )
              ? updated
              : profile
          ).ToArray()
        },
        cancellationToken
      );
      return ToView(
        updated
      );
    }
    finally
    {
      _gate.Release();
    }
  }

  private static WorkspaceProfileData Find(
    WorkspaceProfileDocument document,
    string id
  )
  {
    return document.Profiles.FirstOrDefault(
      profile => string.Equals(
        profile.Id,
        id,
        StringComparison.Ordinal
      )
    ) ?? throw new WorkspaceProfileException(
      "workspace-profile-unavailable",
      "workspace-profile",
      "The workspace profile was not found.",
      false
    );
  }

  private static void EnsureUnique(
    WorkspaceProfileDocument document,
    string canonicalPath,
    string? exceptId
  )
  {
    if (document.Profiles.Any(
      profile => !string.Equals(
        profile.Id,
        exceptId,
        StringComparison.Ordinal
      ) && string.Equals(
        NormalizeComparisonPath(
          profile.Path
        ),
        NormalizeComparisonPath(
          canonicalPath
        ),
        FileSystemPathSemantics.Comparison
      )
    ))
    {
      throw new WorkspaceProfileException(
        "duplicate-workspace-path",
        "workspace-validation",
        "A workspace profile already uses this canonical directory.",
        false
      );
    }
  }

  private static string RequireName(
    string name
  )
  {
    var value = name.Trim();

    if (value.Length is < 1 or > 80)
    {
      throw new WorkspaceProfileException(
        "workspace-name-invalid",
        "workspace-validation",
        "Workspace name must contain between 1 and 80 characters.",
        false
      );
    }

    return value;
  }

  private static string RequirePath(
    string path
  )
  {
    var validation = WorkspacePathValidator.Inspect(
      path
    );

    if (!validation.Valid || validation.Path is null)
    {
      throw new WorkspaceProfileException(
        "workspace-profile-unavailable",
        "workspace-validation",
        validation.Diagnostic
          ?? "The workspace directory is unavailable.",
        true
      );
    }

    return validation.Path;
  }

  private static string NormalizeComparisonPath(
    string path
  )
  {
    return Path.GetFullPath(
      path
    ).TrimEnd(
      Path.DirectorySeparatorChar,
      Path.AltDirectorySeparatorChar
    );
  }

  private static WorkspaceProfileView ToView(
    WorkspaceProfileData profile
  )
  {
    var validation = WorkspacePathValidator.Inspect(
      profile.Path
    );
    return new WorkspaceProfileView(
      profile.Id,
      profile.Name,
      validation.Path
        ?? profile.Path,
      profile.Active,
      profile.HistoryEnabled,
      profile.CreatedAt,
      profile.LastOpenedAt,
      profile.ProjectProfile,
      profile.DefaultModel,
      profile.ValidationProfile,
      validation.Valid,
      validation.Diagnostic,
      profile.PreferredModelProfileId,
      profile.ProcessPermissions.Select(
        permission => new WorkspaceProcessPermissionView(
          permission.Id,
          Path.IsPathFullyQualified(
            permission.Executable
          )
            ? Path.GetFileName(
              permission.Executable
            )
            : permission.Executable,
          permission.ArgumentsDigest,
          permission.ArgumentCount,
          permission.WorkingDirectory,
          permission.CreatedAt
        )
      ).ToArray(),
      profile.Knowledge
    );
  }
}

public static class WorkspacePathValidator
{
  public static TrustedWorkspaceStatus Inspect(
    string? path
  )
  {
    if (string.IsNullOrWhiteSpace(
      path
    ))
    {
      return new TrustedWorkspaceStatus(
        false,
        false,
        null,
        "Not configured",
        null
      );
    }

    try
    {
      if (path.StartsWith(
        @"\\",
        StringComparison.Ordinal
      ))
      {
        return Invalid(
          path,
          "Network paths cannot be trusted workspaces."
        );
      }

      var fullPath = Path.GetFullPath(
        path
      ).TrimEnd(
        Path.DirectorySeparatorChar,
        Path.AltDirectorySeparatorChar
      );
      var root = Path.GetPathRoot(
        fullPath
      )?.TrimEnd(
        Path.DirectorySeparatorChar,
        Path.AltDirectorySeparatorChar
      );

      if (
        OperatingSystem.IsWindows()
        && !string.IsNullOrWhiteSpace(
          root
        )
        && new DriveInfo(
          root
        ).DriveType == DriveType.Network
      )
      {
        return Invalid(
          fullPath,
          "Network paths cannot be trusted workspaces."
        );
      }

      if (string.Equals(
        fullPath,
        root,
        FileSystemPathSemantics.Comparison
      ))
      {
        return Invalid(
          fullPath,
          "Filesystem roots cannot be trusted workspaces."
        );
      }

      if (!Directory.Exists(
        fullPath
      ))
      {
        return Invalid(
          fullPath,
          "The configured directory does not exist."
        );
      }

      if ((
        File.GetAttributes(
          fullPath
        )
        & FileAttributes.ReparsePoint
      ) != 0)
      {
        return Invalid(
          fullPath,
          "Reparse points cannot be used as a trusted workspace."
        );
      }

      _ = Directory.EnumerateFileSystemEntries(
        fullPath
      ).Take(
        1
      ).ToArray();
      return new TrustedWorkspaceStatus(
        true,
        true,
        fullPath,
        "Configured",
        null
      );
    }
    catch (Exception exception) when (
      exception is ArgumentException
      or NotSupportedException
      or PathTooLongException
      or IOException
      or UnauthorizedAccessException
    )
    {
      return Invalid(
        path,
        "The configured directory is invalid or inaccessible."
      );
    }
  }

  private static TrustedWorkspaceStatus Invalid(
    string path,
    string diagnostic
  )
  {
    return new TrustedWorkspaceStatus(
      true,
      false,
      path,
      "Invalid",
      diagnostic
    );
  }
}
