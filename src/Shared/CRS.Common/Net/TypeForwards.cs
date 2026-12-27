using System.Runtime.CompilerServices;
using CRS.Common.Net;

// 历史插件和客户端仍从 Common 解析金融数据接口，保持唯一的运行时类型。
[assembly: TypeForwardedTo(typeof(FinancialDataSettings))]
[assembly: TypeForwardedTo(typeof(FinancialDataRequest))]
[assembly: TypeForwardedTo(typeof(FinancialDataReply))]
[assembly: TypeForwardedTo(typeof(IFinancialDataGateway))]

[assembly: TypeForwardedTo(typeof(BoundedContentReader))]
[assembly: TypeForwardedTo(typeof(HttpRetryAfter))]
