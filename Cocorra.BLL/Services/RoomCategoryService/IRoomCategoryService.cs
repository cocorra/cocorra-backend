using System.Collections.Generic;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.DAL.DTOS.RoomCategoryDto;

namespace Cocorra.BLL.Services.RoomCategoryService;

public interface IRoomCategoryService
{
    Task<Response<IReadOnlyList<RoomCategoryDto>>> GetActiveAsync();
    Task<Response<IReadOnlyList<AdminRoomCategoryDto>>> GetAllForAdminAsync();
    Task<Response<AdminRoomCategoryDto>> CreateAsync(CreateRoomCategoryDto dto, StaffActor actor);
    Task<Response<AdminRoomCategoryDto>> UpdateAsync(int id, UpdateRoomCategoryDto dto, StaffActor actor);
    Task<Response<string>> DeleteAsync(int id, StaffActor actor);
}
