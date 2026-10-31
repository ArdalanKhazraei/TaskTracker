using System.ComponentModel.DataAnnotations;

namespace TaskTracker.Contracts;

public record CreateTaskRequest(
    [Required]
    [MaxLength(200)]
    string Title,

    [MaxLength(2000)]
    string? Description
);