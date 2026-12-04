using System.Net;
using System.Web;
using System.Text;
using System.Security;
using System.Text.Json;
using System.Reflection;
using System.Globalization;
using Amazon.Lambda.Core;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.CognitoIdentityProvider;
using Amazon.CognitoIdentityProvider.Model;
using CurlImpersonate.Http;
using TTLeaguePlayersApp.BackEnd.ClubsAndTournaments.DataStore;
using TTLeaguePlayersApp.BackEnd.ClubsAndTournaments.Lambdas;
using TTLeaguePlayersApp.BackEnd.Cognito;
using TTLeaguePlayersApp.BackEnd.Configuration.DataStore;
using TTLeaguePlayersApp.BackEnd.FrontendEvents;
using TTLeaguePlayersApp.BackEnd.Invites.Lambdas;
using TTLeaguePlayersApp.BackEnd.Invites.DataStore;
using TTLeaguePlayersApp.BackEnd.Kudos.Lambdas;
using TTLeaguePlayersApp.BackEnd.Kudos.DataStore;
using TTLeaguePlayersApp.BackEnd.Strategy;
using TTLeaguePlayersApp.BackEnd.Strategy.Lambdas;
using TTLeaguePlayersApp.BackEnd.Strategy.ScraperProxy;
using TTLeaguePlayersApp.BackEnd.Strategy.DataStore;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.SystemTextJson.DefaultLambdaJsonSerializer))]

namespace TTLeaguePlayersApp.BackEnd.APIGateway;

public partial class ApiGatewayProxyHandler
{
    private readonly GetInviteLambda _getInviteLambda;
    private readonly CreateInviteLambda _createInviteLambda;
    private readonly AcceptInviteLambda _acceptInviteLambda;
    private readonly DeleteInviteLambda _deleteInviteLambda;
    private readonly RetrieveTeamRegistrationsLambda _retrieveTeamRegistrationsLambda;
    private readonly RetrieveTeamPlayersRegistrationsLambda _retrieveTeamPlayersRegistrationsLambda;
    private readonly CreateKudosLambda _createKudosLambda;
    private readonly DeleteKudosLambda _deleteKudosLambda;
    private readonly RetrieveKudosGivenByPlayerLambda _retrieveKudosGivenByPlayerLambda;
    private readonly RetrieveKudosAwardedToTeamLambda _retrieveKudosAwardedToTeamLambda;
    private readonly RetrieveKudosStandingsLambda _retrieveKudosStandingsLambda;
    private readonly RetrieveClubKudosStandingsLambda _retrieveClubKudosStandingsLambda;
    private readonly RetrieveClubLambda _retrieveClubLambda;
    private readonly UpsertClubLambda _upsertClubLambda;
    private readonly DeleteClubLambda _deleteClubLambda;
    private readonly RetrieveAllClubsWithTournamentsLambda _retrieveAllClubsWithTournamentsLambda;
    private readonly RetrieveClubsWithTournamentsByLocationLambda _retrieveClubsWithTournamentsByLocationLambda;
    private readonly UpsertTournamentLambda _upsertTournamentLambda;
    private readonly RetrieveTournamentLambda _retrieveTournamentLambda;
    private readonly RetrieveTournamentsForClubLambda _retrieveTournamentsForClubLambda;
    private readonly DeleteTournamentLambda _deleteTournamentLambda;
    private readonly GetTeamComparisonsLambda _getTeamComparisonsLambda;
    private readonly GetTableProjectionsLambda _getTableProjectionsLambda;
    private readonly string _allowedOrigin;
    private readonly HashSet<string> _allowedOriginsWhitelist;
    private readonly ILoggerObserver _observer;
        
    public ApiGatewayProxyHandler()
    {
        _observer = new LoggerObserver();

        var loader = new Loader();
        var config = loader.GetEnvironmentVariables();

        var strategyScraper = new ScraperProxy();
        Amazon.RegionEndpoint? region = null;
        if (!string.IsNullOrEmpty(config.DynamoDB.AWSRegion))
        {
            region = Amazon.RegionEndpoint.GetBySystemName(config.DynamoDB.AWSRegion);
        }

        var strategyTable = new StrategyCacheDataTable(config.DynamoDB.ServiceLocalUrl, region, config.DynamoDB.TablesNameSuffix);
        var strategyCache = new GetStrategyDataWithCache(strategyTable, config.ActiveSeasonsDataSource,
            season => StrategyProcessorFactory.Create(season, strategyScraper), _observer);
        _getTeamComparisonsLambda = new GetTeamComparisonsLambda(strategyCache, _observer);
        _getTableProjectionsLambda = new GetTableProjectionsLambda(strategyCache, _observer);


        var cognitoUsers = new CognitoUsers(new AmazonCognitoIdentityProviderClient(), config.Cognito.UserPoolId);

        var invitesDataTable = new InvitesDataTable(config.DynamoDB.ServiceLocalUrl, region, config.DynamoDB.TablesNameSuffix);
        var sendInviteEmail = config.ApiGateWay.CreateInviteAutomaticallySendInviteEmail;
        
        _createInviteLambda = new CreateInviteLambda(_observer, invitesDataTable, cognitoUsers, config.FrontEnd.WebsiteBaseUrl, sendInviteEmail, config.EmailForwarder.InviteEmailAddress);
        _getInviteLambda = new GetInviteLambda(_observer, invitesDataTable, cognitoUsers); 
        _acceptInviteLambda = new AcceptInviteLambda(_observer, invitesDataTable, cognitoUsers);
        _deleteInviteLambda = new DeleteInviteLambda(_observer, invitesDataTable);
        _retrieveTeamRegistrationsLambda = new RetrieveTeamRegistrationsLambda(_observer, invitesDataTable);
        _retrieveTeamPlayersRegistrationsLambda = new RetrieveTeamPlayersRegistrationsLambda(_observer, invitesDataTable);

        var kudosDataTable = new KudosDataTable(config.DynamoDB.ServiceLocalUrl, region, config.DynamoDB.TablesNameSuffix);
        _createKudosLambda = new CreateKudosLambda(_observer, kudosDataTable, cognitoUsers);
        _deleteKudosLambda = new DeleteKudosLambda(_observer, kudosDataTable);
        _retrieveKudosGivenByPlayerLambda = new RetrieveKudosGivenByPlayerLambda(_observer, kudosDataTable);
        _retrieveKudosAwardedToTeamLambda = new RetrieveKudosAwardedToTeamLambda(_observer, kudosDataTable);
        _retrieveKudosStandingsLambda = new RetrieveKudosStandingsLambda(_observer, kudosDataTable);
        _retrieveClubKudosStandingsLambda = new RetrieveClubKudosStandingsLambda(_observer, kudosDataTable);

        var clubsAndTournamentsDataTable = new ClubsAndTournamentsDataTable(config.DynamoDB.ServiceLocalUrl, region, config.DynamoDB.TablesNameSuffix);
        _retrieveClubLambda = new RetrieveClubLambda(_observer, clubsAndTournamentsDataTable);
        _upsertClubLambda = new UpsertClubLambda(_observer, clubsAndTournamentsDataTable);
        _deleteClubLambda = new DeleteClubLambda(_observer, clubsAndTournamentsDataTable);
        _retrieveAllClubsWithTournamentsLambda = new RetrieveAllClubsWithTournamentsLambda(_observer, clubsAndTournamentsDataTable);
        _retrieveClubsWithTournamentsByLocationLambda = new RetrieveClubsWithTournamentsByLocationLambda(_observer, clubsAndTournamentsDataTable);
        _upsertTournamentLambda = new UpsertTournamentLambda(_observer, clubsAndTournamentsDataTable);
        _retrieveTournamentLambda = new RetrieveTournamentLambda(_observer, clubsAndTournamentsDataTable);
        _retrieveTournamentsForClubLambda = new RetrieveTournamentsForClubLambda(_observer, clubsAndTournamentsDataTable);
        _deleteTournamentLambda = new DeleteTournamentLambda(_observer, clubsAndTournamentsDataTable);

        _allowedOrigin = "*"; // Environment.GetEnvironmentVariable("ALLOWED_ORIGIN") ?? "*"; replace with DataStore.Configuration
        _allowedOriginsWhitelist = new(StringComparer.OrdinalIgnoreCase);
    }

    public ApiGatewayProxyHandler(GetInviteLambda getInviteLambda, CreateInviteLambda createInviteLambda, AcceptInviteLambda markInviteAcceptedLambda, DeleteInviteLambda deleteInviteLambda, CreateKudosLambda createKudosLambda, DeleteKudosLambda deleteKudosLambda, RetrieveKudosGivenByPlayerLambda retrieveKudosGivenByPlayerLambda, RetrieveKudosAwardedToTeamLambda retrieveKudosAwardedToTeamLambda, RetrieveKudosStandingsLambda retrieveKudosStandingsLambda, InvitesDataTable invitesDataTable, KudosDataTable kudosDataTable, string allowedOrigin, GetTeamComparisonsLambda getTeamComparisonsLambda, GetTableProjectionsLambda getTableProjectionsLambda, ILoggerObserver observer, IEnumerable<string>? allowedOriginsWhitelist = null)
    {
        _getInviteLambda = getInviteLambda;
        _createInviteLambda = createInviteLambda;
        _acceptInviteLambda = markInviteAcceptedLambda;
        _deleteInviteLambda = deleteInviteLambda;
        _retrieveTeamRegistrationsLambda = new RetrieveTeamRegistrationsLambda(new LoggerObserver(), invitesDataTable);
        _retrieveTeamPlayersRegistrationsLambda = new RetrieveTeamPlayersRegistrationsLambda(new LoggerObserver(), invitesDataTable);
        _createKudosLambda = createKudosLambda;
        _deleteKudosLambda = deleteKudosLambda;
        _retrieveKudosGivenByPlayerLambda = retrieveKudosGivenByPlayerLambda;
        _retrieveKudosAwardedToTeamLambda = retrieveKudosAwardedToTeamLambda;
        _retrieveKudosStandingsLambda = retrieveKudosStandingsLambda;
        _retrieveClubKudosStandingsLambda = new RetrieveClubKudosStandingsLambda(new LoggerObserver(), kudosDataTable);
        _retrieveClubLambda = new RetrieveClubLambda(new LoggerObserver(), new ClubsAndTournamentsDataTable(null, null, string.Empty));
        _upsertClubLambda = new UpsertClubLambda(new LoggerObserver(), new ClubsAndTournamentsDataTable(null, null, string.Empty));
        _deleteClubLambda = new DeleteClubLambda(new LoggerObserver(), new ClubsAndTournamentsDataTable(null, null, string.Empty));
        _retrieveAllClubsWithTournamentsLambda = new RetrieveAllClubsWithTournamentsLambda(new LoggerObserver(), new ClubsAndTournamentsDataTable(null, null, string.Empty));
        _retrieveClubsWithTournamentsByLocationLambda = new RetrieveClubsWithTournamentsByLocationLambda(new LoggerObserver(), new ClubsAndTournamentsDataTable(null, null, string.Empty));
        _upsertTournamentLambda = new UpsertTournamentLambda(new LoggerObserver(), new ClubsAndTournamentsDataTable(null, null, string.Empty));
        _retrieveTournamentLambda = new RetrieveTournamentLambda(new LoggerObserver(), new ClubsAndTournamentsDataTable(null, null, string.Empty));
        _retrieveTournamentsForClubLambda = new RetrieveTournamentsForClubLambda(new LoggerObserver(), new ClubsAndTournamentsDataTable(null, null, string.Empty));
        _deleteTournamentLambda = new DeleteTournamentLambda(new LoggerObserver(), new ClubsAndTournamentsDataTable(null, null, string.Empty));
        _allowedOrigin = allowedOrigin; 
        _allowedOriginsWhitelist = new HashSet<string>(allowedOriginsWhitelist ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        _observer = observer;
        _getTeamComparisonsLambda = getTeamComparisonsLambda;
        _getTableProjectionsLambda = getTableProjectionsLambda;
    }

    public async Task<APIGatewayProxyResponse> Dispatch(APIGatewayProxyRequest request, ILambdaContext context)
    {
        
        Dictionary<string, string> requestParameters = new() { ["RequestHttpMethod"] = request.HttpMethod, ["RequestPath"] = request.Path };

        try
        {
            var path = NormalizePath(request.Path);
            var method = (request.HttpMethod ?? string.Empty).ToUpperInvariant();

            var response = (method, path) switch
            {

                //
                // INVITES ENDPOINTS
                //

                // Preflight for /invites
                ("OPTIONS", "/invites") => CreatePreflightResponse("OPTIONS,POST", request),

                // Create a new invite: POST /invites
                ("POST", "/invites") => await HandleCreateInvite(request, context),

                // Method not allowed for /invites
                (var m, "/invites") when m != "POST" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),

                // Team registration status for a club's teams: POST /invites/registrations/club-teams
                // ALL FOUR registrations arms below MUST stay ahead of the /invites/ prefix group that follows. 
                ("OPTIONS", "/invites/registrations/club-teams") => CreatePreflightResponse("OPTIONS,POST", request),

                ("POST", "/invites/registrations/club-teams") => await HandleGetTeamRegistrations(request, context),

                // Registration status of a team's players: POST /invites/registrations/team-players
                ("OPTIONS", "/invites/registrations/team-players") => CreatePreflightResponse("OPTIONS,POST", request),

                ("POST", "/invites/registrations/team-players") => await HandleGetTeamPlayersRegistrations(request, context),

                // Preflight for /invites/{nano_id}
                ("OPTIONS", var p) when p.StartsWith("/invites/") => CreatePreflightResponse("OPTIONS,GET,PATCH,DELETE", request),

                // Update invite: PATCH /invites/{nano_id}
                ("PATCH", var p) when p.StartsWith("/invites/") => await HandlePatchInviteById(request, context),

                // Delete an invite by nano_id: DELETE /invites/{nano_id}
                ("DELETE", var p) when p.StartsWith("/invites/") => await HandleDeleteInviteById(request, context),

                // Get an invite by nano_id: GET /invites/{nano_id}
                ("GET", var p) when p.StartsWith("/invites/") => await HandleGetInviteById(request, context),

                // Method not allowed for /invites/{id}
                (var m, var p) when p.StartsWith("/invites/") && m != "GET" && m != "PATCH" && m != "DELETE" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),


                //
                // KUDOS ENDPOINTS
                //

                // Preflight for /kudos
                ("OPTIONS", "/kudos") => CreatePreflightResponse("OPTIONS,POST,DELETE,GET", request),

                // Create a new kudos: POST /kudos
                ("POST", "/kudos") => await HandleCreateKudos(request, context),

                // Delete a kudos: DELETE /kudos
                ("DELETE", "/kudos") => await HandleDeleteKudos(request, context),

                // Get kudos given by player or to the team: GET /kudos
                ("GET", "/kudos") => await HandleGetKudos(request, context),

                // Method not allowed for /kudos
                (var m, "/kudos") when m != "GET" && m != "POST" && m != "DELETE" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),

                // Preflight for /kudos/standings
                ("OPTIONS", var p) when p.StartsWith("/kudos/standings") => CreatePreflightResponse("OPTIONS,GET", request),

                // Get kudos standings: GET /kudos/standings
                ("GET", "/kudos/standings") => await HandleGetKudosStandings(request, context),

                 // Method not allowed for /kudos/standings
                (var m, "/kudos/standings") when m != "GET" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),

                // Preflight for /kudos/clubstandings
                ("OPTIONS", "/kudos/clubstandings") => CreatePreflightResponse("OPTIONS,POST", request),

                // Get the kudos standings of every team in a club: POST /kudos/clubstandings
                ("POST", "/kudos/clubstandings") => await HandleGetClubKudosStandings(request, context),

                // Method not allowed for /kudos/clubstandings
                (var m, "/kudos/clubstandings") when m != "POST" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),


                //
                // CLUBS ENDPOINTS
                //

                // Preflight for /clubs/{location}/{clubName}
                ("OPTIONS", var p) when IsClubPath(p) => CreatePreflightResponse("OPTIONS,GET,PUT,DELETE", request),

                // GET club
                ("GET", var p) when IsClubPath(p) => await HandleGetClub(request, context),

                // PUT upsert club
                ("PUT", var p) when IsClubPath(p) => await HandleUpsertClub(request, context),

                // DELETE club
                ("DELETE", var p) when IsClubPath(p) => await HandleDeleteClub(request, context),

                // Method not allowed for /clubs/{location}/{clubName}
                (var m, var p) when IsClubPath(p) && m != "PUT" && m != "DELETE" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),

                // Preflight for /clubs/{location}/{clubName}/tournaments
                ("OPTIONS", var p) when IsClubTournamentsPath(p) => CreatePreflightResponse("OPTIONS,GET", request),

                // GET all tournaments for a club (works even when the club's own profile was never created)
                ("GET", var p) when IsClubTournamentsPath(p) => await HandleGetTournamentsForClub(request, context),

                // Method not allowed for /clubs/{location}/{clubName}/tournaments
                (var m, var p) when IsClubTournamentsPath(p) && m != "GET" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),

                // Preflight for /clubs/{location}/{clubName}/tournaments/{tournamentName}
                ("OPTIONS", var p) when IsTournamentPath(p) => CreatePreflightResponse("OPTIONS,PUT,GET,DELETE", request),

                // PUT upsert tournament
                ("PUT", var p) when IsTournamentPath(p) => await HandleUpsertTournament(request, context),

                // GET single tournament
                ("GET", var p) when IsTournamentPath(p) => await HandleGetTournament(request, context),

                // DELETE tournament
                ("DELETE", var p) when IsTournamentPath(p) => await HandleDeleteTournament(request, context),

                // Method not allowed for /clubs/{location}/{clubName}/tournaments/{tournamentName}
                (var m, var p) when IsTournamentPath(p) && m != "PUT" && m != "GET" && m != "DELETE" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),

                // Preflight for /clubs
                ("OPTIONS", "/clubs") => CreatePreflightResponse("OPTIONS,GET", request),

                // GET all clubs and tournaments
                ("GET", "/clubs") => await HandleGetAllClubsWithTournaments(request, context),

                // Method not allowed for /clubs
                (var m, "/clubs") when m != "GET" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),


                //
                // STRATETGY ENDPOINTS
                //

                // Preflight for /strategy/team-comparisons
                ("OPTIONS", "/strategy/team-comparisons") => CreatePreflightResponse("OPTIONS,GET", request),

                // GET two teams comparison for a given league, season, team division
                ("GET", "/strategy/team-comparisons") => await HandleTeamComparisons(request, context),
                
                // Method not allowed for /strategy/team-comparisons
                (var m, "/strategy/team-comparisons") when m != "GET" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),

                // Preflight for /strategy/table-projections
                ("OPTIONS", "/strategy/table-projections") => CreatePreflightResponse("OPTIONS,GET", request),

                // GET table projections for a given league, season, division
                ("GET", "/strategy/table-projections") => await HandleTableProjections(request, context),

                // Method not allowed for /strategy/table-projections
                (var m, "/strategy/table-projections") when m != "GET" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),


                //
                // FRONTEND-EVENTS ENDPOINTS
                //

                // Preflight for /frontend-events
                ("OPTIONS", "/frontend-events") => CreatePreflightResponse("OPTIONS,POST", request),

                // POST a frontend event, log for observability and diagnostics
                ("POST", "/frontend-events") => await HandleFrontendEvent(request, context),

                // Method not allowed for /frontend-events
                (var m, "/frontend-events") when m != "POST" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),


                // ENDPOINTS CURRENTLY NOT USED BY THE FRONTEND


                // Preflight for /clubs/{location}
                ("OPTIONS", var p) when IsClubLocationPath(p) => CreatePreflightResponse("OPTIONS,GET", request),

                // GET clubs and tournaments by location
                ("GET", var p) when IsClubLocationPath(p) => await HandleGetClubsWithTournamentsByLocation(request, context),

                // Method not allowed for /clubs/{location}
                (var m, var p) when IsClubLocationPath(p) && m != "GET" && m != "OPTIONS" => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),



                //
                // UNKNOWN ENDPOINTS
                //

                // Fallback: 404 for unknown paths
                _ => CreateResponse(HttpStatusCode.NotFound, new { message = "Not Found" })
            };

            _observer.OnRuntimeRegularEvent("API DISPATCH COMPLETED",
                source: new() { ["Class"] =  nameof(ApiGatewayProxyHandler), ["Method"] =  nameof(Dispatch) }, 
                context, requestParameters.With((HttpStatusCode)response.StatusCode),
                userClaims: CognitoUsers.GetAuthenticatedUserFromCognitoAuthorizerClaims(request?.RequestContext?.Authorizer?.Claims));
            return response;
        }
        catch (ArgumentException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            _observer.OnRuntimeError(ex, context, requestParameters.With(responseStatusCode));
            return CreateResponse(responseStatusCode, new { message = $"Invalid request: {ex.Message}" });
        }
        catch (InvalidOperationException ex)
        {
            // Default to 400 here; individual handlers can override to 404 where appropriate
            var responseStatusCode = HttpStatusCode.BadRequest;

            _observer.OnRuntimeError(ex, context, requestParameters.With(responseStatusCode));
            return CreateResponse(responseStatusCode, new { message = $"Invalid operation: {ex.Message}" });
        }
        catch (SecurityException ex)
        {
            var responseStatusCode = HttpStatusCode.Forbidden;

            _observer.OnSecurityError(ex, context, requestParameters.With(responseStatusCode));
            return CreateResponse(responseStatusCode, new { message = ex.Message });
        }
        catch (OperationCanceledException ex)
        {
            var responseStatusCode = HttpStatusCode.ServiceUnavailable;

            _observer.OnRuntimeError(ex, context, requestParameters.With(responseStatusCode));
            return CreateResponse(responseStatusCode, new { message = $"Request cancelled: {ex.Message}" });
        }
        catch (Exception ex) when (ex.GetType().FullName?.StartsWith("Amazon.") == true)
        {
            var responseStatusCode = HttpStatusCode.ServiceUnavailable;

            _observer.OnRuntimeCriticalError(ex, context, requestParameters.With(responseStatusCode));
            return CreateResponse(responseStatusCode, new { message = $"Amazon service error: {ex.Message}" });
        }
        catch (Exception ex)
        {
            var responseStatusCode = HttpStatusCode.InternalServerError;

            _observer.OnRuntimeCriticalError(ex, context, requestParameters.With(responseStatusCode));
            return CreateResponse(responseStatusCode, new { message = $"Internal Server Error: {{Additional info: Error type:{ex.GetType()}; Error message:{ex.Message}}}" });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleTeamComparisons(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var source = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleTeamComparisons));
        var parameters = GetInputParameters(request);
        parameters["QueryString"] = JsonSerializer.Serialize(request.QueryStringParameters);
        
        _observer.OnBusinessEvent("GET TEAM COMPARISONS", context, parameters);

        var query = request.QueryStringParameters ?? new Dictionary<string, string>();
        var comparisonRequest = new TeamComparisonsRequest(
            SafeUrlDecode(GetParam(query, "league")),
            SafeUrlDecode(GetParam(query, "season")),
            SafeUrlDecode(GetParam(query, "team_division")),
            SafeUrlDecode(GetParam(query, "team_name")),
            SafeUrlDecode(GetParam(query, "opponent_team_name")));

        var validationErrors = GetMissingStrategyQueryParameters(
            (comparisonRequest.League, "league"),
            (comparisonRequest.Season, "season"),
            (comparisonRequest.TeamDivision, "team_division"),
            (comparisonRequest.TeamName, "team_name"),
            (comparisonRequest.OpponentTeamName, "opponent_team_name"));

        if (validationErrors.Count > 0)
        {
            const string message = "Validation failed";

            _observer.OnRuntimeRegularEvent("GET TEAM COMPARISONS" + " COMPLETED", source, context, parameters.With(HttpStatusCode.BadRequest, message));
            
            return CreateResponse(HttpStatusCode.BadRequest, new { message, errors = validationErrors });
        }

        Dictionary<string, string>? userClaims = null;
        try
        {
            userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);

            var result = await _getTeamComparisonsLambda.HandleAsync(comparisonRequest, userClaims, context);
            var response = result.Body is not null
                ? CreateResponse(HttpStatusCode.OK, result.Body)
                : CreateResponse(HttpStatusCode.Accepted,
                    new { message = "Strategy data is not ready. Try again later.", code = result.Cache.Code, request_id = context.AwsRequestId },
                    new Dictionary<string, string> { ["Retry-After"] = result.Cache.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture) });
            _observer.OnRuntimeRegularEvent("GET TEAM COMPARISONS COMPLETED", source, context, parameters.With((HttpStatusCode)response.StatusCode));
            return response;
        }
        catch (Exception failure) when (failure is not SecurityException)
        {
            return CreateStrategyFailureResponse(failure, "GET TEAM COMPARISONS", source, context, parameters,
                (comparisonRequest.League, comparisonRequest.Season, comparisonRequest.TeamDivision), userClaims);
        }
    }

    private async Task<APIGatewayProxyResponse> HandleTableProjections(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var source = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleTableProjections));
        var parameters = GetInputParameters(request);
        parameters["QueryString"] = JsonSerializer.Serialize(request.QueryStringParameters);

        _observer.OnBusinessEvent("GET TABLE PROJECTIONS", context, parameters);

        var query = request.QueryStringParameters ?? new Dictionary<string, string>();
        var projectionRequest = new TableProjectionsRequest(
            SafeUrlDecode(GetParam(query, "league")),
            SafeUrlDecode(GetParam(query, "season")),
            SafeUrlDecode(GetParam(query, "team_division")));

        var validationErrors = GetMissingStrategyQueryParameters(
            (projectionRequest.League, "league"),
            (projectionRequest.Season, "season"),
            (projectionRequest.TeamDivision, "team_division"));
        if (validationErrors.Count > 0)
        {
            var status = HttpStatusCode.BadRequest;
            const string message = "Validation failed";

            _observer.OnRuntimeRegularEvent("GET TABLE PROJECTIONS" + " COMPLETED", source, context, parameters.With(status, message));

            return CreateResponse(status, new { message, errors = validationErrors });
        }

        Dictionary<string, string>? userClaims = null;
        try
        {
            userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);
            var result = await _getTableProjectionsLambda.HandleAsync(projectionRequest, userClaims, context);
            var response = result.Body is not null
                ? CreateResponse(HttpStatusCode.OK, result.Body)
                : CreateResponse(HttpStatusCode.Accepted,
                    new { message = "Strategy data is not ready. Try again later.", code = result.Cache.Code, request_id = context.AwsRequestId },
                    new Dictionary<string, string> { ["Retry-After"] = result.Cache.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture) });
            _observer.OnRuntimeRegularEvent("GET TABLE PROJECTIONS COMPLETED", source, context, parameters.With((HttpStatusCode)response.StatusCode));
            return response;
        }
        catch (Exception failure) when (failure is not SecurityException)
        {
            return CreateStrategyFailureResponse(failure, "GET TABLE PROJECTIONS", source, context, parameters,
                (projectionRequest.League, projectionRequest.Season, projectionRequest.TeamDivision), userClaims);
        }
    }

    private APIGatewayProxyResponse CreateStrategyFailureResponse(
        Exception failure, string operation, Dictionary<string, string> source, ILambdaContext context,
        Dictionary<string, string> parameters, (string? League, string? Season, string? Division) selection,
        Dictionary<string, string>? userClaims)
    {
        var completionEvent = operation + " COMPLETED";

        if (failure is StrategySelectionNotFoundException)
            return CreateResponse(HttpStatusCode.NotFound, new { message = "The requested Strategy selection was not found." });

        if (failure is Amazon.DynamoDBv2.AmazonDynamoDBException)
        {
            _observer.OnRuntimeError(failure, context, parameters);
            return CreateResponse(HttpStatusCode.ServiceUnavailable,
                new { message = "Strategy data is temporarily unavailable.", code = "strategy_cache_unavailable", request_id = context.AwsRequestId });
        }

        if (failure is ValidationException validationFailure)
        {
            _observer.OnRuntimeRegularEvent(completionEvent, source, context,
                parameters.With(HttpStatusCode.BadRequest, validationFailure.Message));
            return CreateResponse(HttpStatusCode.BadRequest, new { message = validationFailure.Message, errors = validationFailure.Errors });
        }

        if (failure is StrategySeasonNotFoundException missingSeason)
        {
            _observer.OnRuntimeRegularEvent(completionEvent, source, context,
                parameters.With(HttpStatusCode.NotFound, missingSeason.Message));
            return CreateResponse(HttpStatusCode.NotFound, new { message = missingSeason.Message });
        }

        if (failure is StrategySourceCheckException sourceFailure)
        {
            var (status, message, code) = sourceFailure.IsTimeout
                ? (HttpStatusCode.GatewayTimeout, "League data did not arrive in time.", "strategy_source_timeout")
                : (HttpStatusCode.BadGateway, "League data could not be loaded.", "strategy_source_error");

            var diagnostic = new Dictionary<string, string>
            {
                ["League"] = selection.League!,
                ["Season"] = selection.Season!,
                ["Division"] = selection.Division!,
                ["Operation"] = operation,
                ["Source"] = sourceFailure.SourceName,
                ["Stage"] = sourceFailure.Stage
            };
            var originalSourceError = sourceFailure.InnerException ?? sourceFailure;
            for (Exception? cause = originalSourceError; cause is not null; cause = cause.InnerException)
            {
                if (cause is HttpRequestException { StatusCode: { } upstreamStatus })
                    diagnostic.TryAdd("UpstreamStatus", ((int)upstreamStatus).ToString(CultureInfo.InvariantCulture));
                if (cause is CurlException curlFailure)
                    diagnostic.TryAdd("CurlCode", curlFailure.ErrorCode.ToString());
            }

            _observer.OnRuntimeError(originalSourceError, context, diagnostic, userClaims);
            _observer.OnRuntimeRegularEvent(completionEvent, source, context, parameters.With(status));
            return CreateResponse(status, new { message, code, request_id = context.AwsRequestId });
        }

        var original = failure is TargetInvocationException { InnerException: { } constructorError } ? constructorError : failure;
        _observer.OnRuntimeCriticalError(original, context,
            parameters.With(HttpStatusCode.InternalServerError).With("Operation", completionEvent));
        return CreateResponse(HttpStatusCode.InternalServerError, new
        {
            message = "Strategy data could not be prepared.",
            code = "strategy_internal_error",
            request_id = context.AwsRequestId
        });
    }

    private async Task<APIGatewayProxyResponse> HandleFrontendEvent(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var source = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleFrontendEvent));
        var parameters = new Dictionary<string, string>();
        string body;
        try
        {
            body = request.IsBase64Encoded
                ? new UTF8Encoding(false, true).GetString(Convert.FromBase64String(request.Body ?? string.Empty))
                : request.Body ?? string.Empty;
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            _observer.OnRuntimeIrregularEvent("FRONTEND EVENT INVALID", source, context, parameters.With(HttpStatusCode.BadRequest, "Invalid encoded body"));
            return CreateResponse(HttpStatusCode.BadRequest, new { message = "Invalid encoded body" });
        }

        ExtractBodyOrCreateResponseAndNotifyObserver<FrontendApiCallDiagnostic>("FRONTEND EVENT INVALID", context, request.Headers, body, source, parameters, out var diagnostic, out var error);
        if (error != null) return error;
        try
        {
            diagnostic!.Details ??= new();
            diagnostic.Details["user_claims"] = JsonSerializer.SerializeToElement(
                CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers));
            await new FrontendEventsLambda(_observer).HandleAsync(diagnostic!, context);
            return CreateResponse(HttpStatusCode.NoContent);
        }
        catch (ValidationException ex)
        {
            _observer.OnRuntimeIrregularEvent("FRONTEND EVENT INVALID", source, context, parameters.With(HttpStatusCode.BadRequest, ex.Message));
            return CreateResponse(HttpStatusCode.BadRequest, new { message = ex.Message, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleDeleteInviteById(APIGatewayProxyRequest request, ILambdaContext context)
    {

        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleDeleteInviteById));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("DELETE INVITE", context, inParameters);

        ExtractNanoIdOrCreateResponseAndNotifyObserver("DELETE INVITE COMPLETED", context, request.Path, inParameters, fromHere, out string? nanoId, out APIGatewayProxyResponse? createdResponse);
        if (nanoId is null)
            return createdResponse!;

        try
        {
            await _deleteInviteLambda.HandleAsync(nanoId, context);

            _observer.OnRuntimeRegularEvent("DELETE INVITE COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.NoContent));

            return CreateResponse(HttpStatusCode.NoContent);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";

            _observer.OnRuntimeRegularEvent("DELETE INVITE COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));

            return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
        }

    }

    private async Task<APIGatewayProxyResponse> HandleGetInviteById(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleGetInviteById));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("GET INVITE BY ID", context, inParameters);

        ExtractNanoIdOrCreateResponseAndNotifyObserver("GET INVITE BY ID COMPLETED", context, request.Path, inParameters, fromHere, out string? nanoId, out APIGatewayProxyResponse? createdResponse);
        if (nanoId is null)
            return createdResponse!;

        try
        {
            var invite = await _getInviteLambda.HandleAsync(nanoId, context);

            _observer.OnRuntimeRegularEvent("GET INVITE BY ID COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK) );

            return CreateResponse(HttpStatusCode.OK, invite);
        }
        catch (KeyNotFoundException ex)
        {
            var responseStatusCode = HttpStatusCode.NotFound;

            _observer.OnRuntimeRegularEvent("GET INVITE BY ID COMPLETED",fromHere, context, inParameters.With(responseStatusCode) );

            return CreateResponse(responseStatusCode, new { message = ex.Message });
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";

            _observer.OnRuntimeRegularEvent("GET INVITE BY ID COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));

            return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleCreateInvite(APIGatewayProxyRequest request, ILambdaContext context)
    {

        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleCreateInvite));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("CREATE INVITE", context, inParameters);

        ExtractBodyOrCreateResponseAndNotifyObserver("CREATE INVITE COMPLETED", context, request.Headers, request.Body, fromHere, inParameters, 
                                                     out CreateInviteRequest? createRequest, out APIGatewayProxyResponse? createdResponse);
        if (createRequest is null)
            return createdResponse!;

        try
        {
            var createdInvite = await _createInviteLambda.HandleAsync(createRequest, context);

            _observer.OnRuntimeRegularEvent("CREATE INVITE COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.Created));

            var additionalHeaders = new Dictionary<string, string> { { "Location", $"/invites/{createdInvite.NanoId}" } };
            return CreateResponse(HttpStatusCode.Created, createdInvite, additionalHeaders);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";

            _observer.OnRuntimeRegularEvent("CREATE INVITE COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));

            return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandlePatchInviteById(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandlePatchInviteById));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("ACCEPT INVITE", context, inParameters);

        ExtractNanoIdOrCreateResponseAndNotifyObserver("ACCEPT INVITE COMPLETED", context, request.Path, inParameters, fromHere, out string? nanoId, out APIGatewayProxyResponse? createdNanoIdResponse);
        if (nanoId is null)
            return createdNanoIdResponse!;

        ExtractBodyOrCreateResponseAndNotifyObserver("ACCEPT INVITE COMPLETED", context, request.Headers, request.Body, fromHere, inParameters, 
                                                     out PatchInviteRequest? patchRequest, out APIGatewayProxyResponse? createdResponse);
        if (patchRequest is null)
            return createdResponse!;

        if (patchRequest.AcceptedAt is null)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = $"Missing {JsonFieldName.For<CaptainOrPlayerInvite>(nameof(patchRequest.AcceptedAt))}.";

            _observer.OnRuntimeIrregularEvent("ACCEPT INVITE COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));

            return CreateResponse(responseStatusCode, new { message = errorMessage });
        }

        try
        {
            var updatedInvite = await _acceptInviteLambda.HandleAsync(nanoId, patchRequest.AcceptedAt.Value, context);

            _observer.OnRuntimeRegularEvent("ACCEPT INVITE COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));

            return CreateResponse(HttpStatusCode.OK, updatedInvite);
        }
        catch (KeyNotFoundException ex)
        {
            var responseStatusCode = HttpStatusCode.NotFound;

            _observer.OnRuntimeRegularEvent("ACCEPT INVITE COMPLETED", fromHere, context, inParameters.With(responseStatusCode) );

            return CreateResponse(responseStatusCode, new { message = ex.Message });
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";

            _observer.OnRuntimeRegularEvent("ACCEPT INVITE COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));

            return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
        }
        catch(UserNotFoundException ex)
        {
            var responseStatusCode = HttpStatusCode.UnprocessableEntity;

            _observer.OnRuntimeRegularEvent("ACCEPT INVITE COMPLETED", fromHere, context, inParameters.With(responseStatusCode, ex.Message) );

            return CreateResponse(responseStatusCode, new { message = ex.Message });
        }   
        catch (Exception ex) when (ex is TooManyRequestsException || ex is InternalErrorException)
        {
            // Cognito transient exceptions catched to add a Retry-After header.
            // This is safe to automatically retry because AcceptInvitLambda updates Cognito *before* 
            // marking the invite as accepted in DynamoDB. If Cognito fails, the invite remains pending.
            var responseStatusCode = HttpStatusCode.ServiceUnavailable;
            
            _observer.OnRuntimeCriticalError(ex, context, inParameters.With(responseStatusCode));

            var additionalHeaders = new Dictionary<string, string> { { "Retry-After", "900" } };
            return CreateResponse(responseStatusCode, new { message = "Service overloaded or temporarely down, retry." }, additionalHeaders);
        }
    }

    private async Task<APIGatewayProxyResponse> HandleGetTeamRegistrations(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleGetTeamRegistrations));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("GET TEAM REGISTRATIONS", context, inParameters);

        // POST rather than GET because the team-name list travels in the body, and fetch cannot send
        // a GET body. The path is a fixed literal, so there is no id to extract from it.
        ExtractBodyOrCreateResponseAndNotifyObserver("GET TEAM REGISTRATIONS COMPLETED", context, request.Headers, request.Body, fromHere, inParameters,
                                                     out TeamRegistrationsRequest? registrationsRequest, out APIGatewayProxyResponse? extractResponse);
        if (registrationsRequest is null)
            return extractResponse!;

        Dictionary<string, string> userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);

        try
        {
            var registrations = await _retrieveTeamRegistrationsLambda.HandleAsync(registrationsRequest, userClaims, context);

            _observer.OnRuntimeRegularEvent("GET TEAM REGISTRATIONS COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));

            return CreateResponse(HttpStatusCode.OK, registrations);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";

            _observer.OnRuntimeRegularEvent("GET TEAM REGISTRATIONS COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));

            return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleGetTeamPlayersRegistrations(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleGetTeamPlayersRegistrations));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("GET TEAM PLAYERS REGISTRATIONS", context, inParameters);

        // POST for the same reason as the club-teams route: the player-name list travels in the body.
        ExtractBodyOrCreateResponseAndNotifyObserver("GET TEAM PLAYERS REGISTRATIONS COMPLETED", context, request.Headers, request.Body, fromHere, inParameters,
                                                     out TeamPlayersRegistrationsRequest? registrationsRequest, out APIGatewayProxyResponse? extractResponse);
        if (registrationsRequest is null)
            return extractResponse!;

        Dictionary<string, string> userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);

        try
        {
            var registrations = await _retrieveTeamPlayersRegistrationsLambda.HandleAsync(registrationsRequest, userClaims, context);

            _observer.OnRuntimeRegularEvent("GET TEAM PLAYERS REGISTRATIONS COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));

            return CreateResponse(HttpStatusCode.OK, registrations);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";

            _observer.OnRuntimeRegularEvent("GET TEAM PLAYERS REGISTRATIONS COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));

            return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleGetClubKudosStandings(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleGetClubKudosStandings));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("GET CLUB KUDOS STANDINGS", context, inParameters);

        ExtractBodyOrCreateResponseAndNotifyObserver("GET CLUB KUDOS STANDINGS COMPLETED", context, request.Headers, request.Body, fromHere, inParameters,
                                                     out ClubKudosStandingsRequest? clubStandingsRequest, out APIGatewayProxyResponse? extractResponse);
        if (clubStandingsRequest is null)
            return extractResponse!;

        Dictionary<string, string> userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);

        try
        {
            var standings = await _retrieveClubKudosStandingsLambda.HandleAsync(clubStandingsRequest, userClaims, context);

            _observer.OnRuntimeRegularEvent("GET CLUB KUDOS STANDINGS COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));

            return CreateResponse(HttpStatusCode.OK, standings);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";

            _observer.OnRuntimeRegularEvent("GET CLUB KUDOS STANDINGS COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));

            return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleCreateKudos(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleCreateKudos));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("GIVE KUDOS", context, inParameters);

        ExtractBodyOrCreateResponseAndNotifyObserver("GIVE KUDOS COMPLETED", context, request.Headers, request.Body, fromHere, inParameters,
                                                     out CreateKudosRequest? createRequest, out APIGatewayProxyResponse? createdResponse);
        if (createRequest is null)
            return createdResponse!;

        // Extract claims to pass to Lambda for validation
        Dictionary<string, string> userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);

        try
        {
            var createdKudos = await _createKudosLambda.HandleAsync(createRequest, userClaims, context);

            _observer.OnRuntimeRegularEvent("GIVE KUDOS COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.Created));

            return CreateResponse(HttpStatusCode.Created, createdKudos);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";

            _observer.OnRuntimeRegularEvent("GIVE KUDOS COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));

            return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleDeleteKudos(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleDeleteKudos));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("DELETE KUDOS", context, inParameters);

        ExtractBodyOrCreateResponseAndNotifyObserver("DELETE KUDOS COMPLETED", context, request.Headers, request.Body, fromHere, inParameters,
                                                     out DeleteKudosRequest? deleteRequest, out APIGatewayProxyResponse? deleteResponse);
        if (deleteRequest is null)
            return deleteResponse!;

        Dictionary<string, string> userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);

        try
        {
            await _deleteKudosLambda.HandleAsync(deleteRequest, userClaims, context);

            _observer.OnRuntimeRegularEvent("DELETE KUDOS COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.NoContent));

            return CreateResponse(HttpStatusCode.NoContent);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";

            _observer.OnRuntimeRegularEvent("DELETE KUDOS COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));

            return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleGetKudos(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleGetKudos));
        var inParameters = GetInputParameters(request);
        inParameters["QueryString"] = JsonSerializer.Serialize(request.QueryStringParameters);


        var queryParams = request.QueryStringParameters ?? new Dictionary<string, string>();
        
        if (queryParams.ContainsKey("given_by"))
        {
            _observer.OnBusinessEvent("GET PLAYER AWARDED KUDOS", context, inParameters);

            ExtractQueryParametersOrCreateResponseAndNotifyObserver(context, queryParams, fromHere, inParameters,
                                                                    out RetrieveKudosGivenByPlayerRequest? retrieveRequest, out APIGatewayProxyResponse? validationErrorResponse);
            if (retrieveRequest is null)
                return validationErrorResponse!;
            
            Dictionary<string, string> userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);

            try
            {
                var kudosList = await _retrieveKudosGivenByPlayerLambda.HandleAsync(retrieveRequest, userClaims, context);
                _observer.OnRuntimeRegularEvent("GET PLAYER AWARDED KUDOS COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));
                return CreateResponse(HttpStatusCode.OK, kudosList);
            }
            catch (ValidationException ex)
            {
                var responseStatusCode = HttpStatusCode.BadRequest;
                var errorMessage = "Validation failed";
                _observer.OnRuntimeRegularEvent("GET PLAYER AWARDED KUDOS COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));
                return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
            }
        }
        else
        {
            _observer.OnBusinessEvent("GET TEAM RECEIVED KUDOS", context, inParameters);
            ExtractRetrieveKudosAwardedToTeamParametersOrCreateResponseAndNotifyObserver(context, queryParams, fromHere, inParameters,
                                                                                       out RetrieveKudosAwardedToTeamRequest? teamRequest, out APIGatewayProxyResponse? teamValidationErrorResponse);
            if (teamRequest is null)
                return teamValidationErrorResponse!;

            try
            {
                var kudosSummaryList = await _retrieveKudosAwardedToTeamLambda.HandleAsync(teamRequest, context);
                _observer.OnRuntimeRegularEvent("GET TEAM RECEIVED KUDOS COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));
                return CreateResponse(HttpStatusCode.OK, kudosSummaryList);
            }
            catch (ValidationException ex)
            {
                var responseStatusCode = HttpStatusCode.BadRequest;
                var errorMessage = "Validation failed";
                _observer.OnRuntimeRegularEvent("GET TEAM RECEIVED KUDOS COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));
                return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
            }
        }
    }

    private void ExtractRetrieveKudosAwardedToTeamParametersOrCreateResponseAndNotifyObserver(ILambdaContext context, IDictionary<string, string> queryParams, Dictionary<string, string> fromHere, Dictionary<string, string> inParameters, out RetrieveKudosAwardedToTeamRequest? retrieveRequest, out APIGatewayProxyResponse? createdResponse)
    {
        retrieveRequest = new RetrieveKudosAwardedToTeamRequest
        {
            League = SafeUrlDecode(GetParam(queryParams, "league")),
            Season = SafeUrlDecode(GetParam(queryParams, "season")),
            TeamDivision = SafeUrlDecode(GetParam(queryParams, "team_division")),
            TeamName = SafeUrlDecode(GetParam(queryParams, "team_name"))
        };

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(retrieveRequest.League)) errors.Add("league is required");
        if (string.IsNullOrWhiteSpace(retrieveRequest.Season)) errors.Add("season is required");
        if (string.IsNullOrWhiteSpace(retrieveRequest.TeamDivision)) errors.Add("team_division is required");
        if (string.IsNullOrWhiteSpace(retrieveRequest.TeamName)) errors.Add("team_name is required");

        if (errors.Count > 0)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";
            _observer.OnRuntimeRegularEvent("GET TEAM RECEIVED KUDOS COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));
            createdResponse = CreateResponse(responseStatusCode, new { message = errorMessage, errors });
            retrieveRequest = null;
            return;
        }

        createdResponse = null;
    }

    private void ExtractQueryParametersOrCreateResponseAndNotifyObserver(ILambdaContext context, IDictionary<string, string>? queryParams, Dictionary<string, string> fromHere, Dictionary<string, string> inParameters, out RetrieveKudosGivenByPlayerRequest? retrieveRequest, out APIGatewayProxyResponse? createdResponse)
    {
        queryParams ??= new Dictionary<string, string>();
        
        retrieveRequest = new RetrieveKudosGivenByPlayerRequest
        {
            GiverPersonSub = SafeUrlDecode(GetParam(queryParams, "given_by")),
            League = SafeUrlDecode(GetParam(queryParams, "league")),
            Season = SafeUrlDecode(GetParam(queryParams, "season")),
            TeamDivision = SafeUrlDecode(GetParam(queryParams, "team_division")),
            TeamName = SafeUrlDecode(GetParam(queryParams, "team_name"))
        };

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(retrieveRequest.GiverPersonSub)) errors.Add("given_by is required");
        if (string.IsNullOrWhiteSpace(retrieveRequest.League)) errors.Add("league is required");
        if (string.IsNullOrWhiteSpace(retrieveRequest.Season)) errors.Add("season is required");
        if (string.IsNullOrWhiteSpace(retrieveRequest.TeamDivision)) errors.Add("team_division is required");
        if (string.IsNullOrWhiteSpace(retrieveRequest.TeamName)) errors.Add("team_name is required");

        if (errors.Count > 0)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";
            
            _observer.OnRuntimeRegularEvent("GET PLAYER AWARDED KUDOS COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));
            
            createdResponse = CreateResponse(responseStatusCode, new { message = errorMessage, errors });
            retrieveRequest = null;
            return;
        }

        createdResponse = null;
    }

    private async Task<APIGatewayProxyResponse> HandleGetKudosStandings(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleGetKudosStandings));
        var inParameters = GetInputParameters(request);
        inParameters["QueryString"] = JsonSerializer.Serialize(request.QueryStringParameters);

        _observer.OnBusinessEvent("GET KUDOS STANDINGS", context, inParameters);

        var queryParams = request.QueryStringParameters ?? new Dictionary<string, string>();

        ExtractRetrieveKudosStandingsParametersOrCreateResponseAndNotifyObserver(context, queryParams, fromHere, inParameters,
                                                                                 out RetrieveKudosStandingsRequest? standingsRequest, out APIGatewayProxyResponse? validationErrorResponse);
        if (standingsRequest is null)
            return validationErrorResponse!;
        
        try
        {
            var standings = await _retrieveKudosStandingsLambda.HandleAsync(standingsRequest, context);

            _observer.OnRuntimeRegularEvent("GET KUDOS STANDINGS COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));

            return CreateResponse(HttpStatusCode.OK, standings);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";

            _observer.OnRuntimeRegularEvent("GET KUDOS STANDINGS COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));

            return CreateResponse(responseStatusCode, new { message = errorMessage, errors = ex.Errors });
        }
    }

    private void ExtractRetrieveKudosStandingsParametersOrCreateResponseAndNotifyObserver(ILambdaContext context, IDictionary<string, string> queryParams, Dictionary<string, string> fromHere, Dictionary<string, string> inParameters, out RetrieveKudosStandingsRequest? retrieveRequest, out APIGatewayProxyResponse? createdResponse)
    {
        retrieveRequest = new RetrieveKudosStandingsRequest
        {
            League = SafeUrlDecode(GetParam(queryParams, "league")),
            Season = SafeUrlDecode(GetParam(queryParams, "season")),
            TeamDivision = SafeUrlDecode(GetParam(queryParams, "team_division"))
        };

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(retrieveRequest.League)) errors.Add("league is required");
        if (string.IsNullOrWhiteSpace(retrieveRequest.Season)) errors.Add("season is required");
        if (string.IsNullOrWhiteSpace(retrieveRequest.TeamDivision)) errors.Add("team_division is required");

        if (errors.Count > 0)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            var errorMessage = "Validation failed";
            _observer.OnRuntimeRegularEvent("GET KUDOS STANDINGS COMPLETED", fromHere, context, inParameters.With(responseStatusCode, errorMessage));
            createdResponse = CreateResponse(responseStatusCode, new { message = errorMessage, errors });
            retrieveRequest = null;
            return;
        }

        createdResponse = null;
    }

    private static string GetParam(IDictionary<string, string> dict, string key)
    {
        return dict.TryGetValue(key, out var val) ? val : string.Empty;
    }

    private static List<string> GetMissingStrategyQueryParameters(params (string? Value, string Name)[] values)
        => values
            .Where(value => string.IsNullOrWhiteSpace(value.Value))
            .Select(value => $"{value.Name} is required")
            .ToList();

    private void ExtractNanoIdOrCreateResponseAndNotifyObserver(string eventName, ILambdaContext context, string path, Dictionary<string, string> inParameters,  Dictionary<string, string> here, 
                                                out string? nanoId, out APIGatewayProxyResponse? createdResponse)
    {
        TryToExtract(path, out nanoId);
        if (!string.IsNullOrEmpty(nanoId)) {
            createdResponse = null;
            return;
        }
        
        var responseStatusCode = HttpStatusCode.BadRequest;
        var errorMessage = $"Invalid path format. Missing {JsonFieldName.For<CaptainOrPlayerInvite>(nameof(nanoId))}.";

        _observer.OnRuntimeIrregularEvent(eventName, here, context, inParameters.With(responseStatusCode, errorMessage));

        createdResponse = CreateResponse(responseStatusCode, new { message = errorMessage });            
    }

    private void ExtractBodyOrCreateResponseAndNotifyObserver<T>(string eventName, ILambdaContext context, IDictionary<string, string> headers, string body, Dictionary<string, string> fromHere, Dictionary<string, string> inParameters, out T? createRequest, out  APIGatewayProxyResponse?  createdResponse)
        where T : class
    {
        if (!IsJsonContentType(headers, out var contentTypeErrorMessage))
        {
            var responseStatusCode = HttpStatusCode.UnsupportedMediaType;;

            _observer.OnRuntimeIrregularEvent(eventName, fromHere, context, inParameters.With(responseStatusCode, contentTypeErrorMessage).With("Headers", JsonSerializer.Serialize(headers)));

            createRequest = null;
            createdResponse = CreateResponse(responseStatusCode, new { message = contentTypeErrorMessage });
            return ;
        }

        TryDeserialize<T>(body ?? string.Empty, out createRequest, out var bodyErrorStatusCode, out var bodyErrorMessage);

        if (createRequest is null)
        {
            _observer.OnRuntimeIrregularEvent(eventName, fromHere, context, inParameters.With(bodyErrorStatusCode, bodyErrorMessage));

            createdResponse = CreateResponse(bodyErrorStatusCode, new { message = bodyErrorMessage });
            return ;
        }

        createdResponse = null;
    }

    private APIGatewayProxyResponse CreateResponse(HttpStatusCode statusCode)
    {
        var response = CreateResponse(statusCode, new {}, new Dictionary<string, string>());
        response.Body = string.Empty;

        return response;
    }

    private APIGatewayProxyResponse CreateResponse(HttpStatusCode statusCode, object body)
        => CreateResponse(statusCode, body, new Dictionary<string, string>());

    private APIGatewayProxyResponse CreateResponse(HttpStatusCode statusCode, object body, Dictionary<string, string> additionalHeaders)
    {
        var headers = BuildBaseCorsHeaders();
        foreach (var keyVal in additionalHeaders)
        {
            headers[keyVal.Key] = keyVal.Value;
        }

        return new APIGatewayProxyResponse
        {
            StatusCode = (int)statusCode,
            Body =  body is null ? string.Empty : JsonSerializer.Serialize(body, JsonOptions),
            Headers = headers
        };
    }

    private APIGatewayProxyResponse CreatePreflightResponse(string allowedMethods, APIGatewayProxyRequest request)
    {
        var headers = BuildBaseCorsHeaders(request);

        // Respect custom request headers if provided by the browser
        if (request.Headers != null && request.Headers.TryGetValue("Access-Control-Request-Headers", out var reqHeaders))
        {
            headers["Access-Control-Allow-Headers"] = reqHeaders;
        }

        headers["Access-Control-Allow-Methods"] = allowedMethods;
        headers["Access-Control-Max-Age"] = "600"; // cache preflight for 10 minutes
        headers["Vary"] = "Origin,Access-Control-Request-Method,Access-Control-Request-Headers";

        return new APIGatewayProxyResponse
        {
            StatusCode = (int)HttpStatusCode.OK,
            Headers = headers,
            Body = string.Empty
        };
    }

    private Dictionary<string, string> BuildBaseCorsHeaders(APIGatewayProxyRequest? request = null)
    {
        var originFromRequest = request?.Headers != null && request.Headers.TryGetValue("Origin", out var originVal)
            ? originVal
            : null;

        var allowOrigin = ResolveAllowedOrigin(originFromRequest);

        return new Dictionary<string, string>
        {
            { "Access-Control-Allow-Origin", allowOrigin },
            { "Access-Control-Allow-Headers", "Content-Type,Authorization" },
            { "Access-Control-Allow-Credentials", "true" },
            { "Access-Control-Expose-Headers", "Retry-After" },
            { "Content-Type", "application/json; charset=utf-8" },
            { "Vary", "Origin" }
        };
    }

    private static void TryDeserialize<T>(string body, out T? validRequestOrNull, out HttpStatusCode errorStatusCode, out string errorMessage)
    {
        if (string.IsNullOrEmpty(body))
        {
            validRequestOrNull = default;
            errorStatusCode = HttpStatusCode.BadRequest;
            errorMessage = "Empty request body.";
            return;
        }

        try
        {
            validRequestOrNull = JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (Exception ex)
        {
            errorStatusCode = HttpStatusCode.BadRequest;
            errorMessage = $"Invalid request body. {{Additional info: Error type:{ex.GetType()}; Error message:{ex.Message}}}";
            validRequestOrNull = default;
            return;
        }

        if (validRequestOrNull == null)
        {
            errorStatusCode = HttpStatusCode.BadRequest;
            errorMessage = "Invalid request body";
            return;
        }

        errorStatusCode = HttpStatusCode.OK;
        errorMessage = string.Empty;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private static void TryToExtract(string path, out string? id)
    {
        id = null;

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 2)
        {
            id = SafeUrlDecode(segments[1]);
        }
    }

    private string ResolveAllowedOrigin(string? originFromRequest)
    {
        // If whitelist is set, reflect the origin only if it matches; otherwise, fall back to configured _allowedOrigin
        if (!string.IsNullOrWhiteSpace(originFromRequest) && _allowedOriginsWhitelist.Count > 0)
        {
            if (_allowedOriginsWhitelist.Contains(originFromRequest))
            {
                return originFromRequest;
            }
        }
        return _allowedOrigin;
    }

    private static bool IsJsonContentType(IDictionary<string, string>? headers, out string error)
    {
        error = string.Empty;
        if (headers is null) { return true; }

        if (headers.TryGetValue("Content-Type", out var ct) || headers.TryGetValue("content-type", out ct))
        {
            if (!string.IsNullOrWhiteSpace(ct))
            {
                var normalized = ct.ToLowerInvariant();
                if (normalized.Contains("application/json") || normalized.Contains("text/json"))
                {
                    return true;
                }

                error = $"Unsupported Content-Type '{ct}'. Expected application/json.";
                return false;
            }
        }

        // If header absent, be permissive
        return true;
    }

    private static string SafeUrlDecode(string potentiallyUrlEncodedString)
    {
        // Based on the deployment environment and the web server, a url encoded paramater could be received already decoded or not.
        // HttpUtility.UrlDecode handles both encoded and already-decoded strings safely

        if (string.IsNullOrEmpty(potentiallyUrlEncodedString))
            return potentiallyUrlEncodedString;
        
        try
        {
            string decoded = HttpUtility.UrlDecode(potentiallyUrlEncodedString);
            
            return decoded;
        }
        catch
        {
            return potentiallyUrlEncodedString;
        }
    }

    // -------------------------------------------------------------------------
    // Clubs and Tournaments handlers
    // -------------------------------------------------------------------------

    private async Task<APIGatewayProxyResponse> HandleGetAllClubsWithTournaments(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleGetAllClubsWithTournaments));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("GET ALL CLUBS WITH TOURNAMENTS", context, inParameters);

        var result = await _retrieveAllClubsWithTournamentsLambda.HandleAsync(context);

        _observer.OnRuntimeRegularEvent("GET ALL CLUBS WITH TOURNAMENTS COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));
        return CreateResponse(HttpStatusCode.OK, result);
    }

    private async Task<APIGatewayProxyResponse> HandleGetClubsWithTournamentsByLocation(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleGetClubsWithTournamentsByLocation));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("GET CLUBS WITH TOURNAMENTS BY LOCATION", context, inParameters);

        var segments = NormalizePath(request.Path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var location = SafeUrlDecode(segments[1]);

        try
        {
            var result = await _retrieveClubsWithTournamentsByLocationLambda.HandleAsync(location, context);

            _observer.OnRuntimeRegularEvent("GET CLUBS WITH TOURNAMENTS BY LOCATION COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));
            return CreateResponse(HttpStatusCode.OK, result);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            _observer.OnRuntimeRegularEvent("GET CLUBS WITH TOURNAMENTS BY LOCATION COMPLETED", fromHere, context, inParameters.With(responseStatusCode, "Validation failed"));
            return CreateResponse(responseStatusCode, new { message = "Validation failed", errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleUpsertClub(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleUpsertClub));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("CREATE/UPDATE CLUB", context, inParameters);

        var segments = NormalizePath(request.Path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var location = SafeUrlDecode(segments[1]);
        var clubName = SafeUrlDecode(segments[2]);

        ExtractBodyOrCreateResponseAndNotifyObserver("CREATE/UPDATE CLUB COMPLETED", context, request.Headers, request.Body, fromHere, inParameters,
            out UpsertClubRequest? upsertRequest, out APIGatewayProxyResponse? bodyErrorResponse);
        if (upsertRequest is null)
            return bodyErrorResponse!;

        var userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);

        try
        {
            var upsertedClub = await _upsertClubLambda.HandleAsync(location, clubName, upsertRequest, userClaims, context);

            _observer.OnRuntimeRegularEvent("CREATE/UPDATE CLUB COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));
            return CreateResponse(HttpStatusCode.OK, upsertedClub);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            _observer.OnRuntimeRegularEvent("CREATE/UPDATE CLUB COMPLETED", fromHere, context, inParameters.With(responseStatusCode, "Validation failed"));
            return CreateResponse(responseStatusCode, new { message = "Validation failed", errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleGetClub(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleGetClub));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("GET CLUB", context, inParameters);

        var segments = NormalizePath(request.Path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var location = SafeUrlDecode(segments[1]);
        var clubName = SafeUrlDecode(segments[2]);

        try
        {
            var club = await _retrieveClubLambda.HandleAsync(location, clubName, context);

            _observer.OnRuntimeRegularEvent("GET CLUB COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));
            return CreateResponse(HttpStatusCode.OK, club);
        }
        catch (KeyNotFoundException ex)
        {
            var responseStatusCode = HttpStatusCode.NotFound;
            _observer.OnRuntimeRegularEvent("GET CLUB COMPLETED", fromHere, context, inParameters.With(responseStatusCode));
            return CreateResponse(responseStatusCode, new { message = ex.Message });
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            _observer.OnRuntimeRegularEvent("GET CLUB COMPLETED", fromHere, context, inParameters.With(responseStatusCode, "Validation failed"));
            return CreateResponse(responseStatusCode, new { message = "Validation failed", errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleDeleteClub(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleDeleteClub));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("DELETE CLUB", context, inParameters);

        var segments = NormalizePath(request.Path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var location = SafeUrlDecode(segments[1]);
        var clubName = SafeUrlDecode(segments[2]);

        var userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);

        try
        {
            await _deleteClubLambda.HandleAsync(location, clubName, userClaims, context);

            _observer.OnRuntimeRegularEvent("DELETE CLUB COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.NoContent));
            return CreateResponse(HttpStatusCode.NoContent);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            _observer.OnRuntimeRegularEvent("DELETE CLUB COMPLETED", fromHere, context, inParameters.With(responseStatusCode, "Validation failed"));
            return CreateResponse(responseStatusCode, new { message = "Validation failed", errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleUpsertTournament(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleUpsertTournament));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("CREATE/UPDATE TOURNAMENT", context, inParameters);

        var segments = NormalizePath(request.Path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var location       = SafeUrlDecode(segments[1]);
        var clubName       = SafeUrlDecode(segments[2]);
        var tournamentName = SafeUrlDecode(segments[4]);

        ExtractBodyOrCreateResponseAndNotifyObserver("CREATE/UPDATE TOURNAMENT COMPLETED", context, request.Headers, request.Body, fromHere, inParameters,
            out UpsertTournamentRequest? upsertRequest, out APIGatewayProxyResponse? bodyErrorResponse);
        if (upsertRequest is null)
            return bodyErrorResponse!;

        var userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);

        try
        {
            var upsertedTournament = await _upsertTournamentLambda.HandleAsync(location, clubName, tournamentName, upsertRequest, userClaims, context);

            _observer.OnRuntimeRegularEvent("CREATE/UPDATE TOURNAMENT COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));
            return CreateResponse(HttpStatusCode.OK, upsertedTournament);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            _observer.OnRuntimeRegularEvent("CREATE/UPDATE TOURNAMENT COMPLETED", fromHere, context, inParameters.With(responseStatusCode, "Validation failed"));
            return CreateResponse(responseStatusCode, new { message = "Validation failed", errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleGetTournamentsForClub(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleGetTournamentsForClub));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("GET TOURNAMENTS FOR CLUB", context, inParameters);

        var segments = NormalizePath(request.Path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var location = SafeUrlDecode(segments[1]);
        var clubName = SafeUrlDecode(segments[2]);

        try
        {
            var result = await _retrieveTournamentsForClubLambda.HandleAsync(location, clubName, context);

            _observer.OnRuntimeRegularEvent("GET TOURNAMENTS FOR CLUB COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));
            return CreateResponse(HttpStatusCode.OK, result);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            _observer.OnRuntimeRegularEvent("GET TOURNAMENTS FOR CLUB COMPLETED", fromHere, context, inParameters.With(responseStatusCode, "Validation failed"));
            return CreateResponse(responseStatusCode, new { message = "Validation failed", errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleGetTournament(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleGetTournament));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("GET TOURNAMENT", context, inParameters);

        var segments = NormalizePath(request.Path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var location       = SafeUrlDecode(segments[1]);
        var clubName       = SafeUrlDecode(segments[2]);
        var tournamentName = SafeUrlDecode(segments[4]);

        try
        {
            var tournament = await _retrieveTournamentLambda.HandleAsync(location, clubName, tournamentName, context);

            _observer.OnRuntimeRegularEvent("GET TOURNAMENT COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.OK));
            return CreateResponse(HttpStatusCode.OK, tournament);
        }
        catch (KeyNotFoundException ex)
        {
            var responseStatusCode = HttpStatusCode.NotFound;
            _observer.OnRuntimeRegularEvent("GET TOURNAMENT COMPLETED", fromHere, context, inParameters.With(responseStatusCode));
            return CreateResponse(responseStatusCode, new { message = ex.Message });
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            _observer.OnRuntimeRegularEvent("GET TOURNAMENT COMPLETED", fromHere, context, inParameters.With(responseStatusCode, "Validation failed"));
            return CreateResponse(responseStatusCode, new { message = "Validation failed", errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleDeleteTournament(APIGatewayProxyRequest request, ILambdaContext context)
    {
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleDeleteTournament));
        var inParameters = GetInputParameters(request);

        _observer.OnBusinessEvent("DELETE TOURNAMENT", context, inParameters);

        var segments = NormalizePath(request.Path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var location       = SafeUrlDecode(segments[1]);
        var clubName       = SafeUrlDecode(segments[2]);
        var tournamentName = SafeUrlDecode(segments[4]);

        var userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims, request.Headers);

        try
        {
            await _deleteTournamentLambda.HandleAsync(location, clubName, tournamentName, userClaims, context);

            _observer.OnRuntimeRegularEvent("DELETE TOURNAMENT COMPLETED", fromHere, context, inParameters.With(HttpStatusCode.NoContent));
            return CreateResponse(HttpStatusCode.NoContent);
        }
        catch (ValidationException ex)
        {
            var responseStatusCode = HttpStatusCode.BadRequest;
            _observer.OnRuntimeRegularEvent("DELETE TOURNAMENT COMPLETED", fromHere, context, inParameters.With(responseStatusCode, "Validation failed"));
            return CreateResponse(responseStatusCode, new { message = "Validation failed", errors = ex.Errors });
        }
    }

    // Path shape helpers
    // /clubs/{location}                                    -> 2 segments, starts with clubs
    // /clubs/{location}/{clubName}                         -> 3 segments, starts with clubs
    // /clubs/{location}/{clubName}/tournaments             -> 4 segments, segment[3] == tournaments
    // /clubs/{location}/{clubName}/tournaments/{name}      -> 5 segments, segment[3] == tournaments
    private static bool IsClubLocationPath(string p)
    {
        var s = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return s.Length == 2 && s[0].Equals("clubs", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsClubPath(string p)
    {
        var s = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return s.Length == 3 && s[0].Equals("clubs", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsClubTournamentsPath(string p)
    {
        var s = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return s.Length == 4 && s[0].Equals("clubs", StringComparison.OrdinalIgnoreCase)
                             && s[3].Equals("tournaments", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTournamentPath(string p)
    {
        var s = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return s.Length == 5 && s[0].Equals("clubs", StringComparison.OrdinalIgnoreCase)
                             && s[3].Equals("tournaments", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        // Ensure leading slash and remove trailing slash (except for root)
        var p = path.StartsWith('/') ? path : "/" + path;
        return p.Length > 1 && p.EndsWith('/') ? p.TrimEnd('/') : p;
    }
    private Dictionary<string, string>  GetSource(string className, string methodName)
    {
        return new Dictionary<string, string> { ["Class"] = className, ["Method"] = methodName };
    }

    private Dictionary<string, string>  GetInputParameters(APIGatewayProxyRequest request) {
         return new() { ["RequestPath"] = request.Path ?? string.Empty, ["RequestBody"] = request.Body ?? string.Empty };
    }

}
