using System;
using System.Collections.Generic;

namespace Cocorra.DAL.DTOS.Role
{
    public class ManageUserRolesDto
    {
        public Guid UserId { get; set; }
        public List<string> Roles { get; set; } = new List<string>();
        public List<string>? ExpectedRoles { get; set; }
    }
}
