-- Development seed: the consumer, its secret name and its opening pages. Select the migrated ISTDocAi database in SSMS.
-- No SQLCMD mode. The AI models are not here: ISTDocAi registers them itself when it creates its database.
-- BEGIN SETTINGS
DECLARE @ConsumerCode varchar(100)='FWD-UNF', @ProductCode varchar(100)='FWD', @TenantCode varchar(100)='UNF',
 @Name nvarchar(max)=N'Forwarding Local', @ApiKeyHash varchar(max)=NULL,
 @WebhookSecretName varchar(max)=NULL, @CallbackUrl nvarchar(max)=N'https://localhost:44324/api/DocAi/Webhook',
 @MaxPagesPerJob int=200, @DailyPageCap int=2000, @QuotaMode varchar(30)='Prepaid',
 @QuotaWarningPercent int=10, @OpeningPages bigint=100, @RotateKey bit=0;
-- END SETTINGS
DECLARE @RegistrationRequestId uniqueidentifier='cd2479ea-891c-459c-bd93-5be81332db76',
 @OpeningRequestId uniqueidentifier='7bff97ba-fbab-42cb-a6a4-a228ecf46957';
SET NOCOUNT ON; SET XACT_ABORT ON;
IF @ConsumerCode IS NULL OR @ProductCode IS NULL OR @TenantCode IS NULL
 OR DATALENGTH(@ProductCode) NOT BETWEEN 1 AND 20 OR DATALENGTH(@TenantCode) NOT BETWEEN 1 AND 20
 OR @ProductCode COLLATE Latin1_General_100_BIN2 LIKE '%[^A-Z0-9]%'
 OR @TenantCode COLLATE Latin1_General_100_BIN2 LIKE '%[^A-Z0-9]%'
 OR DATALENGTH(@ConsumerCode)>30 OR CONVERT(varbinary(max),@ConsumerCode)<>CONVERT(varbinary(max),@ProductCode+'-'+@TenantCode)
 THROW 50018,'Invalid consumer/product/tenant codes.',1;
IF @ApiKeyHash IS NULL OR DATALENGTH(@ApiKeyHash)<>64 OR @ApiKeyHash COLLATE Latin1_General_100_BIN2 LIKE '%[^0-9A-F]%'
 THROW 50018,'ApiKeyHash must be a 64-character uppercase SHA256 hex hash.',1;
IF @WebhookSecretName IS NULL OR DATALENGTH(@WebhookSecretName) NOT BETWEEN 1 AND 127
 OR @WebhookSecretName COLLATE Latin1_General_100_BIN2 LIKE '%[^A-Za-z0-9-]%'
 OR @Name IS NULL OR LEN(LTRIM(RTRIM(@Name)))=0 OR DATALENGTH(@Name)>400
 THROW 50018,'Invalid name or webhook secret name.',1;
IF @CallbackUrl IS NULL OR DATALENGTH(@CallbackUrl)>800 OR LOWER(LEFT(@CallbackUrl,8))<>N'https://'
 OR LOWER(RIGHT(@CallbackUrl,18))<>N'/api/docai/webhook' OR LEN(@CallbackUrl)<=26
 OR @CallbackUrl LIKE N'%?%' OR @CallbackUrl LIKE N'%#%' OR @CallbackUrl LIKE N'% %' OR @CallbackUrl LIKE N'%\%'
 THROW 50018,'Invalid HTTPS callback URL.',1;
DECLARE @Authority nvarchar(max)=SUBSTRING(@CallbackUrl,9,CHARINDEX(N'/',@CallbackUrl+N'/',9)-9);
IF LEN(@Authority)=0 OR @Authority LIKE N'%@%' THROW 50018,'Invalid callback authority.',1;
IF @MaxPagesPerJob IS NULL OR @MaxPagesPerJob NOT BETWEEN 1 AND 2000 OR @DailyPageCap IS NULL OR @DailyPageCap<1
 OR @QuotaMode IS NULL OR @QuotaMode NOT IN ('Prepaid','Unlimited') OR @QuotaWarningPercent IS NULL OR @QuotaWarningPercent NOT BETWEEN 1 AND 50
 OR @OpeningPages IS NULL OR @OpeningPages NOT BETWEEN 1 AND 1000000 OR @RotateKey IS NULL
 THROW 50018,'Invalid limits, quota settings or opening pages.',1;
DECLARE @Text nvarchar(max)=@Name+@CallbackUrl, @Index int=1;
WHILE @Index<=DATALENGTH(@Text)/2 BEGIN
 IF UNICODE(SUBSTRING(@Text,@Index,1))<32 OR UNICODE(SUBSTRING(@Text,@Index,1)) BETWEEN 127 AND 159
 THROW 50018,'Control characters forbidden.',1;
 SET @Index+=1;
END;
BEGIN TRY
 BEGIN TRANSACTION;
 DECLARE @Count bigint, @id smallint, @Hash binary(32)=CONVERT(binary(32),@ApiKeyHash,2), @Changed bit=0, @OpeningAdded bit=0;
 SELECT @Count=COUNT_BIG(*) FROM dbo.Consumers WITH(TABLOCKX,HOLDLOCK);
 SELECT @id=ConsumerId FROM dbo.Consumers WHERE Code=@ConsumerCode;
 IF EXISTS(SELECT 1 FROM dbo.Consumers WHERE (ApiKeyHash1=@Hash OR ApiKeyHash2=@Hash) AND (@id IS NULL OR ConsumerId<>@id))
 THROW 50018,'API key hash belongs to another consumer.',1;
 IF @id IS NULL BEGIN
  IF EXISTS(SELECT 1 FROM dbo.Consumers WHERE ProductCode=@ProductCode AND TenantCode=@TenantCode)
   THROW 50018,'Product/tenant belongs to another consumer.',1;
  INSERT dbo.Consumers(Code,Name,ProductCode,TenantCode,ApiKeyHash1,WebhookSecretName,CallbackUrl,MaxPagesPerJob,DailyPageCap,QuotaMode,QuotaWarningPercent)
  VALUES(@ConsumerCode,@Name,@ProductCode,@TenantCode,@Hash,@WebhookSecretName,@CallbackUrl,@MaxPagesPerJob,@DailyPageCap,@QuotaMode,@QuotaWarningPercent);
  SET @id=CONVERT(smallint,SCOPE_IDENTITY()); SET @Changed=1;
 END ELSE BEGIN
  IF NOT EXISTS(SELECT 1 FROM dbo.Consumers WHERE ConsumerId=@id AND IsActive=1 AND Name=@Name AND ProductCode=@ProductCode AND TenantCode=@TenantCode
   AND MaxPagesPerJob=@MaxPagesPerJob AND DailyPageCap=@DailyPageCap AND QuotaMode=@QuotaMode AND QuotaWarningPercent=@QuotaWarningPercent)
   THROW 50018,'Existing consumer settings differ; no changes.',1;
  IF NOT EXISTS(SELECT 1 FROM dbo.Consumers WHERE ConsumerId=@id AND ApiKeyHash1=@Hash AND WebhookSecretName=@WebhookSecretName AND CallbackUrl=@CallbackUrl) BEGIN
   IF @RotateKey=0 THROW 50018,'Existing hash, secret name or callback differs; use RotateKey=1 explicitly.',1;
   UPDATE dbo.Consumers SET ApiKeyHash1=@Hash,WebhookSecretName=@WebhookSecretName,CallbackUrl=@CallbackUrl WHERE ConsumerId=@id;
   SET @Changed=1;
  END;
 END;
 EXEC dbo.AcquirePageQuotaLock @ConsumerId=@id;
 DECLARE @Operator nvarchar(200)=LEFT(CONCAT(SUSER_SNAME(),N'@',HOST_NAME()),200), @Note nvarchar(400)=N'Development opening pages',
  @RegisterPayload nvarchar(1200)=CONCAT(N'Register|',@ConsumerCode,N'|',@OpeningPages,N'|',@QuotaMode,N'|',@QuotaWarningPercent,N'|DevSetup|Development registration');
 DECLARE @Payload nvarchar(1200)=CONCAT(N'TopUp|',@OpeningPages,N'|0||10|0|0|0|',@Operator,N'|',@Note);
 IF EXISTS(SELECT 1 FROM dbo.PageQuotaOperatorRequests WHERE RequestId=@RegistrationRequestId)
  AND NOT EXISTS(SELECT 1 FROM dbo.PageQuotaOperatorRequests WHERE RequestId=@RegistrationRequestId AND ConsumerId=@id AND Payload=@RegisterPayload)
  THROW 50018,'Registration RequestId differs; no changes.',1;
 IF NOT EXISTS(SELECT 1 FROM dbo.PageQuotaOperatorRequests WHERE RequestId=@RegistrationRequestId)
  INSERT dbo.PageQuotaOperatorRequests(RequestId,ConsumerId,Payload) VALUES(@RegistrationRequestId,@id,@RegisterPayload);
 IF EXISTS(SELECT 1 FROM dbo.PageQuotaOperatorRequests WHERE RequestId=@OpeningRequestId) BEGIN
  IF NOT EXISTS(SELECT 1 FROM dbo.PageQuotaOperatorRequests WHERE RequestId=@OpeningRequestId AND ConsumerId=@id AND Payload=@Payload)
   THROW 50018,'Opening RequestId differs; no changes.',1;
 END ELSE BEGIN
  IF EXISTS(SELECT 1 FROM dbo.PageAllowanceGrants WHERE RequestId=@OpeningRequestId) THROW 50018,'Opening RequestId already used.',1;
  INSERT dbo.PageAllowanceGrants(ConsumerId,Pages,Kind,OriginalGrantId,OperatorIdentity,Note,RequestId)
   VALUES(@id,@OpeningPages,'TopUp',NULL,@Operator,@Note,@OpeningRequestId);
  INSERT dbo.PageQuotaOperatorRequests(RequestId,ConsumerId,Payload) VALUES(@OpeningRequestId,@id,@Payload);
  SET @OpeningAdded=1;
  SET @Changed=1;
 END;
 COMMIT;
 IF @Changed=0 PRINT 'already applied'; ELSE PRINT 'development seed applied';
 SELECT @Changed AS Changed, @OpeningAdded AS OpeningAdded;
END TRY
BEGIN CATCH
 IF XACT_STATE()<>0 ROLLBACK;
 THROW;
END CATCH;
