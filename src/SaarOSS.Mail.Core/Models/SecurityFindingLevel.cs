// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Models;

public enum SecurityFindingLevel { Information, Suspicion, Severe }

public static class SecurityFindingLabels
{
    public static string Caption(this SecurityFindingLevel level) => level switch
    {
        SecurityFindingLevel.Severe => "Sicherheitswarnung",
        SecurityFindingLevel.Suspicion => "Verdachtsmerkmal",
        _ => "Information"
    };
}
