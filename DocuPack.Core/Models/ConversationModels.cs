using System;
using System.Collections.Generic;

namespace DocuPack.Core.Models;

public record ConversationSession(
    string Id,
    string PackId,
    string Title,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public record ConversationMessage(
    string Id,
    string SessionId,
    string Role,
    string Content,
    string? CitationsJson,
    DateTime CreatedAtUtc);