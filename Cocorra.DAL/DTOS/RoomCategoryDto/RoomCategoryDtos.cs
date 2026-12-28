using System;
using System.ComponentModel.DataAnnotations;
using Cocorra.DAL.Models;

namespace Cocorra.DAL.DTOS.RoomCategoryDto;

public class RoomCategoryDto
{
    public int Id { get; set; }
    public string NameAr { get; set; } = string.Empty;
    public string NameEn { get; set; } = string.Empty;
    public int SortOrder { get; set; }
}

public class AdminRoomCategoryDto
{
    public int Id { get; set; }
    public string NameAr { get; set; } = string.Empty;
    public string NameEn { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public bool IsActive { get; set; }
    public bool IsBuiltIn { get; set; }
    public int RoomCount { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public class CreateRoomCategoryDto
{
    [Required]
    [MaxLength(RoomCategoryRules.MaxNameLength)]
    public string NameAr { get; set; } = string.Empty;

    [Required]
    [MaxLength(RoomCategoryRules.MaxNameLength)]
    public string NameEn { get; set; } = string.Empty;

    [Range(RoomCategoryRules.MinSortOrder, RoomCategoryRules.MaxSortOrder)]
    public int? SortOrder { get; set; }
}

public class UpdateRoomCategoryDto
{
    [Required]
    [MaxLength(RoomCategoryRules.MaxNameLength)]
    public string NameAr { get; set; } = string.Empty;

    [Required]
    [MaxLength(RoomCategoryRules.MaxNameLength)]
    public string NameEn { get; set; } = string.Empty;

    [Required]
    [Range(RoomCategoryRules.MinSortOrder, RoomCategoryRules.MaxSortOrder)]
    public int? SortOrder { get; set; }

    [Required]
    public bool? IsActive { get; set; }
}
