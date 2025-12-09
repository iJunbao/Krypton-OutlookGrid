Imports System.Collections.Concurrent
Imports System.Collections.Generic
Imports System.Net.Http
Imports System.Text
Imports System.Text.Json
Imports System.Threading
Imports System.Threading.Tasks

Namespace ZuploIntegration

    ''' <summary>
    ''' Strongly typed options used by <see cref="ZuploApiCallManager"/>.
    ''' </summary>
    Public Class ZuploApiOptions
        Public Property GatewayBaseUrl As String
        Public Property ApiKey As String
        Public Property MaxConcurrentRequests As Integer = 5
        Public Property RequestsPerInterval As Integer = 50
        Public Property Interval As TimeSpan = TimeSpan.FromSeconds(60)
        Public Property DefaultTimeout As TimeSpan = TimeSpan.FromSeconds(30)
        Public Property MaxRetries As Integer = 2
        Public Property RetryBaseDelay As TimeSpan = TimeSpan.FromMilliseconds(200)
        Public Property AdditionalHeaders As IDictionary(Of String, String)

        Public Sub New()
            AdditionalHeaders = New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
        End Sub

        Public Sub Validate()
            If String.IsNullOrWhiteSpace(GatewayBaseUrl) Then
                Throw New ArgumentException("GatewayBaseUrl must be provided.", NameOf(GatewayBaseUrl))
            End If

            If String.IsNullOrWhiteSpace(ApiKey) Then
                Throw New ArgumentException("ApiKey must be provided.", NameOf(ApiKey))
            End If

            If MaxConcurrentRequests <= 0 Then
                Throw New ArgumentOutOfRangeException(NameOf(MaxConcurrentRequests))
            End If

            If RequestsPerInterval <= 0 Then
                Throw New ArgumentOutOfRangeException(NameOf(RequestsPerInterval))
            End If
        End Sub
    End Class

    ''' <summary>
    ''' Manages outbound calls to Zuplo, enforcing client-side rate limiting, concurrency
    ''' control, and resilient retries to keep your upstream API under control.
    ''' </summary>
    Public Class ZuploApiCallManager
        Implements IDisposable

        Private ReadOnly _client As HttpClient
        Private ReadOnly _semaphore As SemaphoreSlim
        Private ReadOnly _timestamps As ConcurrentQueue(Of DateTime)
        Private ReadOnly _options As ZuploApiOptions
        Private Shared ReadOnly _jsonOptions As JsonSerializerOptions = New JsonSerializerOptions With {
            .PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            .PropertyNameCaseInsensitive = True
        }
        Private Shared ReadOnly _random As ThreadLocal(Of Random) = New ThreadLocal(Of Random)(Function() New Random())
        Private _disposed As Boolean

        Public Sub New(options As ZuploApiOptions)
            If options Is Nothing Then Throw New ArgumentNullException(NameOf(options))
            options.Validate()
            _options = options

            _client = New HttpClient() With {
                .BaseAddress = New Uri(options.GatewayBaseUrl, UriKind.Absolute),
                .Timeout = options.DefaultTimeout
            }
            _client.DefaultRequestHeaders.Add("x-api-key", options.ApiKey)
            For Each header In options.AdditionalHeaders
                _client.DefaultRequestHeaders.Remove(header.Key)
                _client.DefaultRequestHeaders.Add(header.Key, header.Value)
            Next

            _semaphore = New SemaphoreSlim(options.MaxConcurrentRequests, options.MaxConcurrentRequests)
            _timestamps = New ConcurrentQueue(Of DateTime)()
        End Sub

        Public Async Function SendJsonAsync(Of TRequest, TResponse)(method As HttpMethod, relativePath As String, payload As TRequest, Optional cancellationToken As CancellationToken = Nothing) As Task(Of TResponse)
            Dim content As HttpContent = Nothing
            If payload IsNot Nothing Then
                Dim json = JsonSerializer.Serialize(payload, _jsonOptions)
                content = New StringContent(json, Encoding.UTF8, "application/json")
            End If

            Using response = Await SendAsync(method, relativePath, content, cancellationToken).ConfigureAwait(False)
                Dim responseBody = Await response.Content.ReadAsStringAsync().ConfigureAwait(False)
                response.EnsureSuccessStatusCode()

                If GetType(TResponse) Is GetType(String) Then
                    Return CType(CType(responseBody, Object), TResponse)
                End If

                Return JsonSerializer.Deserialize(Of TResponse)(responseBody, _jsonOptions)
            End Using
        End Function

        Public Async Function SendAsync(method As HttpMethod, relativePath As String, content As HttpContent, Optional cancellationToken As CancellationToken = Nothing) As Task(Of HttpResponseMessage)
            If String.IsNullOrWhiteSpace(relativePath) Then
                Throw New ArgumentException("relativePath must be provided.", NameOf(relativePath))
            End If

            Await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(False)
            Try
                Dim bufferedContent As Byte() = Nothing
                Dim contentType As String = Nothing

                If content IsNot Nothing Then
                    bufferedContent = Await content.ReadAsByteArrayAsync().ConfigureAwait(False)
                    If content.Headers.ContentType IsNot Nothing Then
                        contentType = content.Headers.ContentType.ToString()
                    End If
                    content.Dispose()
                End If

                Dim attempt = 0
                While True
                    Await EnforceRateLimitAsync(cancellationToken).ConfigureAwait(False)
                    Dim normalizedPath = relativePath.TrimStart("/"c)
                    Dim requestContent As HttpContent = Nothing
                    If bufferedContent IsNot Nothing Then
                        requestContent = New ByteArrayContent(bufferedContent)
                        If Not String.IsNullOrEmpty(contentType) Then
                            requestContent.Headers.TryAddWithoutValidation("Content-Type", contentType)
                        End If
                    End If

                    Using request = New HttpRequestMessage(method, normalizedPath)
                        If requestContent IsNot Nothing Then
                            request.Content = requestContent
                        End If

                        Dim response As HttpResponseMessage = Nothing

                        Try
                            response = Await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(False)
                            If Not ShouldRetry(response.StatusCode) OrElse attempt >= _options.MaxRetries Then
                                Return response
                            End If

                            response.Dispose()
                        Catch ex As HttpRequestException When attempt < _options.MaxRetries
                            ' fall through to retry logic
                        End Try
                    End Using

                    attempt += 1
                    Dim delay = ComputeDelay(attempt)
                    Await Task.Delay(delay, cancellationToken).ConfigureAwait(False)
                End While
            Finally
                _semaphore.Release()
            End Try
        End Function

        Private Function ShouldRetry(statusCode As System.Net.HttpStatusCode) As Boolean
            Return statusCode = System.Net.HttpStatusCode.RequestTimeout OrElse
                   statusCode = CType(429, System.Net.HttpStatusCode) OrElse
                   CInt(statusCode) >= 500
        End Function

        Private Function ComputeDelay(attempt As Integer) As TimeSpan
            Dim jitter = TimeSpan.FromMilliseconds(_random.Value.Next(0, 100))
            Dim exponential = TimeSpan.FromMilliseconds(_options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1))
            Return exponential + jitter
        End Function

        Private Async Function EnforceRateLimitAsync(cancellationToken As CancellationToken) As Task
            While True
                Dim now = DateTime.UtcNow
                Dim windowStart = now - _options.Interval

                Dim timestamp As DateTime
                While _timestamps.TryPeek(timestamp) AndAlso timestamp < windowStart
                    _timestamps.TryDequeue(timestamp)
                End While

                If _timestamps.Count < _options.RequestsPerInterval Then
                    _timestamps.Enqueue(now)
                    Exit While
                End If

                Dim earliest As DateTime
                If _timestamps.TryPeek(earliest) Then
                    Dim waitFor = earliest.Add(_options.Interval) - now
                    If waitFor < TimeSpan.Zero Then
                        waitFor = TimeSpan.FromMilliseconds(50)
                    End If
                    Await Task.Delay(waitFor, cancellationToken).ConfigureAwait(False)
                Else
                    Await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(False)
                End If
            End While
        End Function

        Protected Overridable Sub Dispose(disposing As Boolean)
            If _disposed Then Return
            If disposing Then
                _client.Dispose()
                _semaphore.Dispose()
            End If
            _disposed = True
        End Sub

        Public Sub Dispose() Implements IDisposable.Dispose
            Dispose(True)
            GC.SuppressFinalize(Me)
        End Sub
    End Class

    ''' <summary>
    ''' Example DTO and usage demonstrating how to call Zuplo with the manager.
    ''' </summary>
    Public Module ZuploUsageExample

        Public Class InvoicePayload
            Public Property InvoiceId As String
            Public Property Amount As Decimal
            Public Property Currency As String
            Public Property DueDate As DateTime
        End Class

        Public Class InvoiceResponse
            Public Property RequestId As String
            Public Property Status As String
        End Class

        Public Async Function PushInvoicesAsync(invoices As IEnumerable(Of InvoicePayload), cancellationToken As CancellationToken) As Task
            Dim options = New ZuploApiOptions With {
                .GatewayBaseUrl = "https://your-gateway-id.gw.zuplo.dev/",
                .ApiKey = Environment.GetEnvironmentVariable("ZUPLO_API_KEY"),
                .MaxConcurrentRequests = 3,
                .RequestsPerInterval = 120,
                .Interval = TimeSpan.FromMinutes(1)
            }

            Using manager = New ZuploApiCallManager(options)
                For Each invoice In invoices
                    Dim response = Await manager.SendJsonAsync(Of InvoicePayload, InvoiceResponse)(HttpMethod.Post, "billing/invoices", invoice, cancellationToken).ConfigureAwait(False)
                    Console.WriteLine($"Invoice {invoice.InvoiceId} accepted with status {response.Status}")
                Next
            End Using
        End Function

    End Module

End Namespace
