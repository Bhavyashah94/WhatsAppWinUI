namespace WhatsApp.Protocol.AppState;

/// <summary>
/// WhatsApp AppState sync protocol constants and action types.
/// </summary>
public enum WmrSyncAction
{
    Set = 0,
    Remove = 1
}

public static class AppStateCollections
{
    public const string Regular = "regular";
    public const string RegularLow = "regular_low";
    public const string RegularHigh = "regular_high";
    public const string CriticalUnblockLow = "critical_unblock_low";
    public const string CriticalBlock = "critical_block";
}

public static class AppStateActions
{
    public const string Star = "star";
    public const string Contact = "contact";
    public const string Mute = "mute";
    public const string PinDeprecated = "pin";
    public const string Pin = "pin_v1";
    public const string SettingPushName = "setting_pushName";
    public const string LabelEdit = "label_edit";
    public const string LabelJid = "label_jid";
    public const string LabelSublist = "label_sublist";
    public const string QuickReply = "quick_reply";
    public const string LocaleSetting = "setting_locale";
    public const string Archive = "archive";
    public const string MarkChatAsRead = "markChatAsRead";
    public const string ClearChat = "clearChat";
    public const string DeleteMessageForMe = "deleteMessageForMe";
    public const string Sentinel = "sentinel";
    public const string UnarchiveChatsSetting = "setting_unarchiveChats";
    public const string DeleteChat = "deleteChat";
    public const string AndroidUnsupportedActions = "android_unsupported_actions";
    public const string PrimaryFeature = "primary_feature";
    public const string Subscription = "subscription";
    public const string Nux = "nux";
    public const string Agent = "deviceAgent";
    public const string TimeFormat = "time_format";
    public const string UserStatusMute = "userStatusMute";
    public const string PrimaryVersion = "primary_version";
    public const string RemoveRecentSticker = "removeRecentSticker";
    public const string ChatAssignment = "agentChatAssignment";
    public const string ChatAssignmentOpenedStatus = "agentChatAssignmentOpenedStatus";
    public const string FavoriteSticker = "favoriteSticker";
    public const string PnForLidChat = "pnForLidChat";
    public const string ShareOwnPn = "shareOwnPn";
    public const string ExternalWebBeta = "external_web_beta";
    public const string MarketingMessage = "marketingMessage";
    public const string MarketingMessageBroadcast = "marketingMessageBroadcast";
    public const string StatusPrivacy = "status_privacy";
    public const string BotWelcomeRequest = "bot_welcome_request";
    public const string LabelReordering = "label_reordering";
    public const string PaymentInfo = "payment_info";
    public const string CustomPaymentMethods = "custom_payment_methods";
    public const string LockChat = "lock";
    public const string ChatLockSettings = "setting_chatLock";
    public const string DeviceCapabilities = "device_capabilities";
    public const string DeviceCapabilitiesV2 = "device_capabilities_v2";
    public const string DisableLinkPreviews = "setting_disableLinkPreviews";
    public const string NoteEdit = "note_edit";
    public const string Favorites = "favorites";
    public const string MerchantPaymentPartner = "merchant_payment_partner";
    public const string AvatarUpdated = "avatar_updated_action";
    public const string AiThreadRename = "ai_thread_rename";
    public const string AiThreadDelete = "ai_thread_delete";
    public const string AiThreadPin = "thread_pin";
    public const string VoipRelayAllCalls = "setting_relayAllCalls";
    public const string CallLog = "call_log";
    public const string WaffleAccountLinkState = "waffle_account_link_state";
    public const string PaymentTos = "payment_tos";
    public const string Broadcast = "broadcast";
    public const string BroadcastJid = "broadcast_jid";
    public const string BusinessBroadcastList = "business_broadcast_list";
    public const string BusinessBroadcastCampaign = "business_broadcast_campaign";
    public const string DetectedOutcomeStatus = "detected_outcomes_status_action";
    public const string InteractiveMessageAction = "interactive_message_action";
    public const string LidContact = "lid_contact";
    public const string AdsCtwaPerCustomerDataSharing = "ctwaPerCustomerDataSharing";
    public const string SettingsSync = "settings_sync";
    public const string NctSaltSync = "nct_salt_sync";
    public const string BusinessBroadcastInsights = "business_broadcast_insights_sync";
    public const string ContactManagerMetadata = "contact_manager_metadata";
    public const string CustomerData = "customer_data";
    public const string OutContact = "out_contact";
    public const string SubscriptionsSyncV2 = "subscriptions_sync_v2";
    public const string BizAiSettingsNudge = "biz_ai_settings_nudge";
    public const string WasaRootSecret = "wasa_root_secret";
    public const string GroupHistoryToggle = "group_history_toggle";
    public const string BBProPendingCustomerBaseAction = "bb_pro_pending_customer_base_action";
}

public enum SyncdCollectionState
{
    Success,
    SuccessHasMore,
    Conflict,
    ConflictHasMore,
    ErrorRetry,
    ErrorFatal,
    ErrorResourceLimit,
    Blocked
}

public enum SyncdCollectionSyncState
{
    UpToDate,
    Dirty,
    FailingFiniteRetry,
    Fatal,
    Blocked
}

public enum SyncdActionState
{
    Success,
    Malformed,
    Orphan,
    Unsupported,
    Skipped,
    Failed
}

public enum SyncdConflictResolutionState
{
    ApplyRemoteAndDropLocal,
    SkipRemote,
    SkipRemoteAndDropLocal
}

public enum SyncdDataType
{
    Patch,
    Snapshot,
    Local
}

public static class SyncdDefaults
{
    public const int BackoffMinTimeoutMs = 1_000;
    public const int BackoffMaxTimeoutMs = 3_600_000;
    public const int BackoffBase = 2;
    public const long FiniteFailureExpiryMs = 2L * 24 * 60 * 60 * 1_000;
    public const ulong DefaultCollectionVersion = 0;
    public const int MutationNameIndex = 0;
    public const int LabelAssociationSyncVersion = 3;
    public const int LabelSublistSyncVersion = 1;
    public const int ContactManagerMetadataSyncVersion = 1;
    public const int ChatAssignmentSyncVersion = 7;
}
