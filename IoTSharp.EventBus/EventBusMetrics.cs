namespace IoTSharp.EventBus
{
    /// <summary>
    /// 消息队列统计信息
    /// </summary>
    public class EventBusMetrics
    {
        /// <summary>
        /// 消息队列服务器总数
        /// </summary>
        public int Servers { get; set; }
        /// <summary>
        /// 订阅器总数
        /// </summary>
        public int Subscribers { get; set; }
        /// <summary>
        /// 发布成功数量
        /// </summary>
        public int PublishedSucceeded { get; set; }
        /// <summary>
        /// 接收成功数量
        /// </summary>
        public int ReceivedSucceeded { get; set; }

        /// <summary>
        /// 发布失败数量
        /// </summary>
        public int PublishedFailed { get; set; }
        /// <summary>
        /// 接受数量
        /// </summary>
        public int ReceivedFailed { get; set; }
        /// <summary>
        /// 当前待消费消息数量
        /// </summary>
        public int PendingMessages { get; set; }

        /// <summary>各主题下一生产位点之和。提供方不支持或累计量超过 Int64 时为 null。</summary>
        public long? PublishedTotal { get; set; }

        /// <summary>配置组下一消费位点之和，包含按策略处理的消息。缺组、位点越界或溢出时为 null。</summary>
        public long? AcknowledgedTotal { get; set; }

        /// <summary>各主题可核验的积压总量。存在未知积压或溢出时为 null。</summary>
        public long? PendingTotal { get; set; }

        /// <summary>平台运行明细，仅系统管理员可见。其他提供方可以不提供。</summary>
        public List<EventBusTopicMetrics>? Topics { get; set; }

        /// <summary>隐藏平台内部订阅状态，保留缓存快照供有权查看明细的用户使用。</summary>
        internal EventBusMetrics WithoutTopics()
        {
            if (Topics is null)
                return this;
            var copy = (EventBusMetrics)MemberwiseClone();
            copy.Topics = null;
            return copy;
        }

        /// <summary>
        ///时间 列表 
        /// </summary>
        public List<string> DayHour { get; set; }
        /// <summary>
        /// 对应DayHour的每小时发布成功数组
        /// </summary>
        public List<int> PublishSuccessed { get; set; }
        /// <summary>
        /// 对应DayHour的每小时发布失败数组
        /// </summary>
        public List<int> PublishFailed { get; set; }
        /// <summary>
        /// 对应DayHour的每小时订阅成功数组
        /// </summary>
        public List<int> SubscribeSuccessed { get; set; }
        /// <summary>
        /// 对应DayHour的每小时订阅失败数组
        /// </summary>
        public List<int> SubscribeFailed { get; set; }
        public EventBusMetrics()
        {
            DayHour = new List<string>();
            PublishSuccessed = new List<int>();
            PublishFailed = new List<int>();
            SubscribeSuccessed = new List<int>();
            SubscribeFailed = new List<int>();
        }
        public EventBusMetrics(List<string> dayHour, List<int> publishSuccessed, List<int> publishFailed, List<int> subscribeSuccessed, List<int> subscribeFailed)
        {
            DayHour = dayHour;
            PublishSuccessed = publishSuccessed;
            PublishFailed = publishFailed;
            SubscribeSuccessed = subscribeSuccessed;
            SubscribeFailed = subscribeFailed;
        }

    }
}
