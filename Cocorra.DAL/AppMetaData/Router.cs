namespace Cocorra.DAL.AppMetaData
{
    public static class Router
    {
        public const string Root = "Api";
        public const string Version = "V1";
        public const string Rule = Root + "/" + Version + "/";

        public static class AuthenticationRouting
        {
            public const string Prefix = Rule + "Authentication";
            public const string Register = Prefix + "/Register";
            public const string Login = Prefix + "/Login";
            public const string SubmitMbti = Prefix + "/SubmitMbti";
            public const string ForgotPassword = Prefix + "/ForgotPassword";
            public const string UpdateFcmToken = Prefix + "/UpdateFcmToken";
            public const string ConfirmEmail = Prefix + "/ConfirmEmail"; // POST (JSON body); GET (query string) is deprecated
            public const string ResendOtp = Prefix + "/ResendOtp"; // POST
            public const string ResetPassword = Prefix + "/ResetPassword"; // POST
            public const string ReRecordVoice = Prefix + "/ReRecordVoice"; // POST
            public const string UpdatePassword = Prefix + "/UpdatePassword"; // PUT
            public const string DeleteAccount = Prefix + "/DeleteAccount"; // DELETE
            public const string DeleteAccountWithCredentials = Prefix + "/DeleteAccountWithCredentials"; // POST (anonymous; backs the public /delete-account page)
            public const string RefreshToken = Prefix + "/RefreshToken"; // POST
            public const string RevokeToken = Prefix + "/RevokeToken"; // POST
        }

        public static class AdminRouting
        {
            public const string Prefix = Rule + "Admin";

            public const string GetAll = Prefix + "/Users";               // GET
            public const string GetById = Prefix + "/User/{id}";          // GET
            public const string VoiceUrl = Prefix + "/User/{id:guid}/VoiceUrl"; // GET: 15-min presigned URL to the voice recording
            public const string Update = Prefix + "/User/{id}";           // PUT
            public const string Delete = Prefix + "/User/{id}";           // DELETE           
            public const string ChangeStatus = Prefix + "/User/ChangeStatus/{id}"; // PUT
            public const string BulkChangeStatus = Prefix + "/Users/BulkChangeStatus"; // PUT

            public const string ResetPassword = Prefix + "/ResetPassword/{id}"; // POST
            public const string Stats = Prefix + "/Dashboard/Stats";      // GET
            public const string Feedback = Prefix + "/Feedback";          // GET ?roomId=&rating=&pageNumber=&pageSize=
            public const string InviteStats = Prefix + "/Invites/Stats";  // GET ?from=&to=&roomId=&inviterUserId=
            public const string SystemLogs = Prefix + "/SystemLogs";      // GET ?level=&search=&from=&to=&pageNumber=&pageSize=
            public const string AuditLogs = Prefix + "/AuditLogs";        // GET ?action=&actorUserId=&targetUserId=&search=&from=&to=&pageNumber=&pageSize=
            public const string BroadcastNotification = Prefix + "/BroadcastNotification"; // POST

            public const string VoiceReviewsPending = Prefix + "/VoiceReviews/Pending";           // GET ?pageNumber=&pageSize=
            public const string VoiceReviewVoiceUrl = Prefix + "/VoiceReviews/{id}/VoiceUrl";     // GET: id is an opaque review ref
            public const string VoiceReviewDecision = Prefix + "/VoiceReviews/{id}/Decision";     // POST
            public const string StaffActivity = Prefix + "/Staff/{userId:guid}/Activity";        // GET ?category=&actionType=&fromUtc=&toUtc=&targetUserId=&pageNumber=&pageSize=
        }
        public static class RolesRouting
        {
            public const string Prefix = Rule + "Roles";
            public const string GetRoles = Prefix + "/List";               // GET
            public const string GetRoleById = Prefix + "/{id}";            // GET
            public const string Create = Prefix + "/Create";               // POST
            public const string Update = Prefix + "/Update";               // PUT
            public const string UpdateDisplayName = Prefix + "/{id}/DisplayName"; // PUT
            public const string Delete = Prefix + "/Delete/{id}";          // DELETE
            public const string ManageUserRoles = Prefix + "/ManageUser";  // POST
            public const string GetUsersInRole = Prefix + "/Users/{roleName}"; // GET
            public const string CreateUser = Prefix + "/CreateUser";       // POST
        }
        public static class RoomRouting
        {
            public const string Prefix = Rule + "Room";
            public const string Create = Prefix + "/Create";                                // POST
            public const string Join = Prefix + "/{roomId:guid}/Join";                      // POST
            public const string Approve = Prefix + "/{roomId:guid}/Approve/{userId:guid}";  // POST
            public const string State = Prefix + "/{roomId:guid}/State";                    // GET
            public const string ParticipantMbti = Prefix + "/{roomId:guid}/Participants/{userId:guid}/Mbti"; // GET (room staff only)
            public const string Feed = Prefix + "/Feed";                                    // GET
            public const string Categories = Prefix + "/Categories";                        // GET
            public const string ToggleReminder = Prefix + "/{roomId:guid}/toggle-reminder"; // POST
            public const string Start = Prefix + "/{roomId:guid}/Start";                    // POST
            public const string End = Prefix + "/{roomId:guid}/End";                        // POST
            public const string Token = Prefix + "/{roomId:guid}/Token";                      // GET
            public const string AdminHistory = Prefix + "/admin/history";                    // GET
            public const string AdminFeed = Prefix + "/admin/feed";                          // GET
            public const string AdminHosts = Prefix + "/admin/hosts";                        // GET
            public const string Feedback = Prefix + "/{roomId:guid}/Feedback";              // POST
            public const string FeedbackMe = Prefix + "/{roomId:guid}/Feedback/Me";         // GET
            public const string FeedbackSummary = Prefix + "/{roomId:guid}/Feedback/Summary"; // GET
            public const string Invites = Prefix + "/{roomId:guid}/Invites";                // POST
            public const string ShareLink = Prefix + "/{roomId:guid}/ShareLink";            // GET
            public const string RegenerateShareLink = Prefix + "/{roomId:guid}/RegenerateShareLink"; // POST
            public const string ByInvite = Prefix + "/ByInvite/{inviteToken}";             // GET
            public const string CreationSuggestions = Prefix + "/CreationSuggestions";      // GET
            public const string RecentTopics = Prefix + "/RecentTopics";                    // GET
            public const string RequestJoin = Prefix + "/{roomId:guid}/RequestJoin";        // POST
            public const string JoinRequests = Prefix + "/{roomId:guid}/JoinRequests";      // GET
            public const string RespondToJoinRequest = Prefix + "/{roomId:guid}/JoinRequests/{userId:guid}/Respond"; // POST
            public const string ApproveAllJoinRequests = Prefix + "/{roomId:guid}/JoinRequests/ApproveAll"; // POST
            public const string MyJoinStatus = Prefix + "/{roomId:guid}/MyJoinStatus";      // GET
            public const string HostApproval = Prefix + "/{roomId:guid}/HostApproval";      // PUT
        }

        public static class InviteRouting
        {
            public const string Prefix = Rule + "Invites";
            public const string Resolve = Prefix + "/{inviteCode}";          // GET (anonymous)
            public const string Accept = Prefix + "/{inviteCode}/Accept";    // POST
            public const string Revoke = Prefix + "/{inviteCode}";           // DELETE
        }

        public static class ProfileRouting
        {
            public const string Prefix = Rule + "Profile";
            public const string UpdateAvatarPreset = Prefix + "/update-avatar-preset"; // PUT
        }

        public static class SupportRouting
        {
            public const string Prefix = Rule + "Support";
            public const string SubmitTicket = Prefix + "/Ticket"; // POST
            public const string SubmitReport = Prefix + "/Report"; // POST
            public const string AdminReports = Prefix + "/admin/reports"; // GET ?category=&status=&pageNumber=&pageSize=
            public const string AdminReportById = Prefix + "/admin/reports/{id:guid}"; // GET: records a Report.Viewed audit entry
            public const string AdminUpdateReportStatus = Prefix + "/admin/reports/{id:guid}/status"; // PUT
            public const string AdminTakeReportAction = Prefix + "/admin/reports/{id:guid}/action"; // POST
            public const string AdminReportMessageContext = Prefix + "/admin/reports/{id:guid}/message-context"; // GET: records a Report.ContextViewed audit entry
            public const string AdminReportScreenshotUrl = Prefix + "/admin/reports/{id:guid}/screenshot-url"; // GET: 15-min presigned URL
            public const string AdminTickets = Prefix + "/admin/tickets"; // GET: paged
            public const string AdminTicketById = Prefix + "/admin/tickets/{id:guid}"; // GET: records a Ticket.Viewed audit entry
            public const string AdminUpdateTicketStatus = Prefix + "/admin/tickets/{id:guid}/status"; // PUT
            public const string AdminTicketScreenshotUrl = Prefix + "/admin/tickets/{id:guid}/screenshot-url"; // GET: 15-min presigned URL
            public const string MyChat = Prefix + "/chat/my-chat"; // GET
        }

        public static class BlockRouting
        {
            public const string Prefix = Rule + "Users";
            public const string Block = Prefix + "/block/{target}"; // POST
            public const string Unblock = Prefix + "/unblock/{target}"; // DELETE
        }

        public static class AnalyticsRouting
        {
            public const string Prefix = Rule + "Analytics";
            public const string Summary       = Prefix + "/Summary";         // GET ?from=&to=
            public const string UserGrowth    = Prefix + "/Users/Growth";    // GET ?granularity=&from=&to=&limit=
            public const string Rooms         = Prefix + "/Rooms";           // GET ?from=&to=&limit=
            public const string Participation = Prefix + "/Participation";   // GET ?from=&to=&limit=
            public const string Reports       = Prefix + "/Reports";         // GET ?from=&to=&limit=
            public const string Funnel        = Prefix + "/Funnel";          // GET ?steps=&from=&to=
            public const string Retention     = Prefix + "/Retention";       // GET ?cohortEvent=&activeEvent=&from=&to=
            public const string ActiveRooms   = Prefix + "/Rooms/Active";    // GET ?from=&to=&limit=
            public const string PeakHours     = Prefix + "/PeakHours";       // GET ?from=&to=
            public const string VoiceDropOff  = Prefix + "/VoiceVerification/DropOff"; // GET ?from=&to=
            public const string ActiveVsPassive = Prefix + "/Participation/ActiveVsPassive"; // GET ?from=&to=

            // AN-007 / AN-006 / AN-012 additions. Additive routes: the legacy Funnel and
            // Retention routes keep serving until the dashboard cuts over page by page.
            public const string ActivationFunnel = Prefix + "/Activation/Funnel";  // GET ?from=&to=
            public const string ReturnRate       = Prefix + "/Return/Weekly";      // GET ?from=&to=&weeks=
            public const string MetricsRegistry  = Prefix + "/Metrics/Registry";   // GET

            // AN-020..AN-023. All additive; none replaces an existing route.
            public const string SupplyHealth  = Prefix + "/Supply/Health";       // GET ?granularity=&from=&to=
            public const string ReportRate    = Prefix + "/Safety/ReportRate";   // GET ?from=&to=
            public const string ReviewLatency = Prefix + "/Review/Latency";      // GET ?from=&to=
            public const string Support       = Prefix + "/Support";             // GET ?from=&to=
            public const string SystemHealth  = Prefix + "/System/Health";       // GET
            public const string Backfill      = Prefix + "/System/Backfill";     // POST ?from=&to=&force=
            public const string Social        = Prefix + "/Social";              // GET ?from=&to=
            public const string Mbti          = Prefix + "/Mbti/Dichotomies";    // GET ?from=&to=
            public const string CohortGrid    = Prefix + "/Return/CohortGrid";   // GET ?from=&to=
            public const string DecisionCenter = Prefix + "/Decisions";          // GET
            public const string LiveKitWebhook = Rule + "Webhooks/LiveKit";       // POST (signature auth)

            // AN-027 / M-400. Additive. Steps are fixed by the room flow, so unlike
            // /Analytics/Activation/Funnel this route takes no `steps` parameter.
            public const string StageFunnel   = Prefix + "/Participation/StageFunnel"; // GET ?from=&to=

            // A-1. The dashboard's landing view: the north star plus its inputs, with a
            // period-over-period comparison. Supersedes /Analytics/Summary, which returns one
            // aggregate trust verdict over components of differing trust. Summary stays live
            // until the dashboard cuts over.
            public const string PlatformHealth = Prefix + "/Platform/Health"; // GET ?from=&to=&compareTo=
        }
    
        public static class TextRoomRouting
        {
            public const string Prefix = Rule + "TextRooms";
            public const string List = Prefix;                                         // GET
            public const string ById = Prefix + "/{roomId:guid}";                      // GET: TextRoomClientConfigDto
            public const string Messages = Prefix + "/{roomId:guid}/Messages";         // GET ?beforeId=&limit=
            public const string ReportMessage = Prefix + "/Messages/{messageId:long}/Report"; // POST
        }

        public static class TextRoomAdminRouting
        {
            public const string Prefix = Rule + "Admin/TextRooms";
            public const string Overview = Prefix + "/Overview";                       // GET
            public const string Presets = Prefix + "/Presets";                         // GET
            public const string Settings = Prefix + "/Settings";                       // GET, PUT (Admin only)
            public const string Create = Prefix;                                       // POST
            public const string ById = Prefix + "/{roomId:guid}";                      // GET, PUT
            public const string Close = Prefix + "/{roomId:guid}/Close";               // POST
            public const string Schedules = Prefix + "/Schedules";                     // GET, POST
            public const string ScheduleById = Prefix + "/Schedules/{scheduleId:guid}"; // PUT, DELETE
            public const string ScheduleEnabled = Prefix + "/Schedules/{scheduleId:guid}/Enabled"; // PUT
            public const string DeleteMessage = Prefix + "/Messages/{messageId:long}/Delete"; // POST {reason}
            public const string MuteUser = Prefix + "/{roomId:guid}/Mute/{userId:guid}"; // POST {minutes, reason}
            public const string KickUser = Prefix + "/{roomId:guid}/Kick/{userId:guid}"; // POST {reason}
        }

        public static class WordDictionaryRouting
        {
            public const string Prefix = Rule + "Admin/WordDictionary";
            public const string List = Prefix;                                         // GET ?search=&category=&severity=&action=&isActive=&pageNumber=&pageSize=
            public const string Create = Prefix;                                       // POST
            public const string ById = Prefix + "/{id:guid}";                          // PUT, DELETE
            public const string Active = Prefix + "/{id:guid}/Active";                 // PUT {isActive}
            public const string Bulk = Prefix + "/Bulk";                               // POST
            public const string Test = Prefix + "/Test";                               // POST {text}
        }

        public static class RoomCategoryAdminRouting
        {
            public const string Prefix = Rule + "Admin/RoomCategories";
            public const string List = Prefix;                                         // GET
            public const string Create = Prefix;                                       // POST
            public const string ById = Prefix + "/{id:int}";                           // PUT, DELETE
        }

        public static class OccasionRouting
        {
            public const string Prefix = Rule + "Occasions";
            public const string Dates = Prefix + "/Dates";                            // GET (anonymous)
        }

        public static class RecycleBinRouting
        {
            public const string Prefix = Rule + "Admin/RecycleBin";
            public const string List = Prefix;                                         // GET ?type=&search=&pageNumber=&pageSize=
            public const string Summary = Prefix + "/Summary";                         // GET
            public const string Restore = Prefix + "/{type}/{id}/Restore";             // POST
            public const string Purge = Prefix + "/{type}/{id}/Purge";                 // POST {reason}
        }
}
}