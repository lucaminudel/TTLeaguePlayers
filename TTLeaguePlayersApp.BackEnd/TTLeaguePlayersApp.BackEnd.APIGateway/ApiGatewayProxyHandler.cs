using System.Net;
using System.Net.Http.Headers;
using System.Web;
using System.Text;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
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
using TTLeaguePlayersApp.BackEnd.MatchPlanning;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.DataStore;
using TTLeaguePlayersApp.BackEnd.MatchPlanning.Lambdas;
using TTLeaguePlayersApp.BackEnd.Strategy;
using TTLeaguePlayersApp.BackEnd.Strategy.Lambdas;
using TTLeaguePlayersApp.BackEnd.Strategy.ScraperProxy;
using TTLeaguePlayersApp.BackEnd.Strategy.DataStore;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.SystemTextJson.DefaultLambdaJsonSerializer))]

namespace TTLeaguePlayersApp.BackEnd.APIGateway;

public partial class ApiGatewayProxyHandler
{
    private const string MatchPlanningDateFormat = "yyyyMMdd";
    private const string OptimisticLockConflict = "optimistic_lock_conflict";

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
    private readonly ListMatchPlansLambda? _listMatchPlansLambda;
    private readonly SetAvailabilityRequestsLambda? _setAvailabilityRequestsLambda;
    private readonly SubmitAvailabilityRepliesLambda? _submitAvailabilityRepliesLambda;
    private readonly SetMatchLineupLambda? _setMatchLineupLambda;
    private readonly UpdateMatchKickoffLambda? _updateMatchKickoffLambda;
    private readonly DeleteMatchPlanLambda? _deleteMatchPlanLambda;
    private readonly bool _matchPlanningUsesLocalTable;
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

        var matchPlanningTable = new MatchPlanningDataTable(config.DynamoDB.ServiceLocalUrl, region, config.DynamoDB.TablesNameSuffix);
        _listMatchPlansLambda = new ListMatchPlansLambda(_observer, matchPlanningTable);
        _setAvailabilityRequestsLambda = new SetAvailabilityRequestsLambda(_observer, matchPlanningTable);
        _submitAvailabilityRepliesLambda = new SubmitAvailabilityRepliesLambda(_observer, matchPlanningTable);
        _setMatchLineupLambda = new SetMatchLineupLambda(_observer, matchPlanningTable);
        _updateMatchKickoffLambda = new UpdateMatchKickoffLambda(_observer, matchPlanningTable);
        _deleteMatchPlanLambda = new DeleteMatchPlanLambda(_observer, matchPlanningTable);
        _matchPlanningUsesLocalTable = config.DynamoDB.ServiceLocalUrl is not null;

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

    public ApiGatewayProxyHandler(GetInviteLambda getInviteLambda, CreateInviteLambda createInviteLambda, AcceptInviteLambda markInviteAcceptedLambda, DeleteInviteLambda deleteInviteLambda, CreateKudosLambda createKudosLambda, DeleteKudosLambda deleteKudosLambda, RetrieveKudosGivenByPlayerLambda retrieveKudosGivenByPlayerLambda, RetrieveKudosAwardedToTeamLambda retrieveKudosAwardedToTeamLambda, RetrieveKudosStandingsLambda retrieveKudosStandingsLambda, InvitesDataTable invitesDataTable, KudosDataTable kudosDataTable, string allowedOrigin, GetTeamComparisonsLambda getTeamComparisonsLambda, GetTableProjectionsLambda getTableProjectionsLambda, ILoggerObserver observer, IEnumerable<string>? allowedOriginsWhitelist = null, IMatchPlanningDataTable? matchPlanningDataTable = null)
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
        if (matchPlanningDataTable is not null)
        {
            _listMatchPlansLambda = new ListMatchPlansLambda(_observer, matchPlanningDataTable);
            _setAvailabilityRequestsLambda = new SetAvailabilityRequestsLambda(_observer, matchPlanningDataTable);
            _submitAvailabilityRepliesLambda = new SubmitAvailabilityRepliesLambda(_observer, matchPlanningDataTable);
            _setMatchLineupLambda = new SetMatchLineupLambda(_observer, matchPlanningDataTable);
            _updateMatchKickoffLambda = new UpdateMatchKickoffLambda(_observer, matchPlanningDataTable);
            _deleteMatchPlanLambda = new DeleteMatchPlanLambda(_observer, matchPlanningDataTable);
        }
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

            var matchPlanningRoute = GetMatchPlanningRoute(request.Resource, path);

            var response = (method, path) switch
            {
                //
                // MATCH PLANNING ENDPOINTS
                //
                ("OPTIONS", _) when matchPlanningRoute == "fixtures" => CreatePreflightResponse("OPTIONS,GET", request),
                ("OPTIONS", _) when matchPlanningRoute is "requests" or "replies" => CreatePreflightResponse("OPTIONS,POST", request),
                ("OPTIONS", _) when matchPlanningRoute == "lineup" => CreatePreflightResponse("OPTIONS,PUT", request),
                ("OPTIONS", _) when matchPlanningRoute == "match-date-time" => CreatePreflightResponse("OPTIONS,PATCH", request),
                ("OPTIONS", _) when matchPlanningRoute == "fixture" => CreatePreflightResponse("OPTIONS,DELETE", request),

                ("GET", _) when matchPlanningRoute == "fixtures" => await HandleListMatchPlans(request, context),
                ("POST", _) when matchPlanningRoute == "requests" => await HandleAvailabilityRequests(request, context),
                ("POST", _) when matchPlanningRoute == "replies" => await HandleAvailabilityReplies(request, context),
                ("PUT", _) when matchPlanningRoute == "lineup" => await HandleMatchLineup(request, context),
                ("PATCH", _) when matchPlanningRoute == "match-date-time" => await HandleMatchKickoff(request, context),
                ("DELETE", _) when matchPlanningRoute == "fixture" => await HandleDeleteMatchPlan(request, context),
                _ when matchPlanningRoute is not null => CreateResponse(HttpStatusCode.MethodNotAllowed, new { message = "Method Not Allowed" }),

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
        catch (TimeoutException ex) when (NormalizePath(request.Path).StartsWith("/match-planning/", StringComparison.Ordinal))
        {
            var responseStatusCode = HttpStatusCode.ServiceUnavailable;
            _observer.OnRuntimeError(ex, context, requestParameters.With(responseStatusCode));
            return CreateResponse(responseStatusCode, new { message = "Match Planning storage is temporarily unavailable." });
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

    private async Task<APIGatewayProxyResponse> HandleListMatchPlans(APIGatewayProxyRequest request, ILambdaContext context)
    {
        const string operation = ListMatchPlansLambda.Operation;
        const string completionEvent = operation + " COMPLETED";
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleListMatchPlans));
        var inParameters = GetInputParameters(request, includeQueryString: true);

        _observer.OnBusinessEvent(operation, context, inParameters);

        ExtractPlanningPathOrCreateResponseAndNotifyObserver(completionEvent, request, context, fromHere, inParameters,
            includeFixture: false, out var team, out _, out var pathErrorResponse);
        if (pathErrorResponse is not null)
            return pathErrorResponse;

        var userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims,
            _matchPlanningUsesLocalTable ? request.Headers : null!);

        try
        {
            var handler = _listMatchPlansLambda ?? throw new InvalidOperationException("Match Planning handlers are not configured.");
            var fixtures = await handler.HandleAsync(team, userClaims, context);
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With(HttpStatusCode.OK));
            return CreateResponse(HttpStatusCode.OK, new { fixtures = fixtures.Select(MatchPlanResponse).ToArray() });
        }
        catch (ValidationException ex)
        {
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With(HttpStatusCode.BadRequest, ex.Message));
            return CreateResponse(HttpStatusCode.BadRequest, new { message = ex.Message, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleAvailabilityRequests(APIGatewayProxyRequest request, ILambdaContext context)
    {
        const string operation = SetAvailabilityRequestsLambda.Operation;
        const string completionEvent = operation + " COMPLETED";
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleAvailabilityRequests));
        var inParameters = GetInputParameters(request, includeQueryString: true);

        _observer.OnBusinessEvent(operation, context, inParameters);

        ExtractPlanningPathOrCreateResponseAndNotifyObserver(completionEvent, request, context, fromHere, inParameters,
            includeFixture: false, out var team, out _, out var pathErrorResponse);
        if (pathErrorResponse is not null)
            return pathErrorResponse;

        ExtractBodyOrCreateResponseAndNotifyObserver(completionEvent, context, request.Headers, request.Body, fromHere, inParameters,
            out AvailabilityRequestsBody? body, out var bodyErrorResponse, exactJsonContentType: true);
        if (body is null)
            return bodyErrorResponse!;

        var userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims,
            _matchPlanningUsesLocalTable ? request.Headers : null!);

        try
        {
            var handler = _setAvailabilityRequestsLambda ?? throw new InvalidOperationException("Match Planning handlers are not configured.");
            var entries = body.Fixtures?.Select(entry =>
                entry is null ? null! : new AvailabilityRequest(entry.ToWrite(), entry.Requested)).ToArray();
            var results = await handler.HandleAsync(team, entries, userClaims, context);
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With(HttpStatusCode.OK));
            return CreateResponse(HttpStatusCode.OK, new { results = results.Select(MatchPlanningResultBody).ToArray() });
        }
        catch (ValidationException ex)
        {
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With(HttpStatusCode.BadRequest, ex.Message));
            return CreateResponse(HttpStatusCode.BadRequest, new { message = ex.Message, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleAvailabilityReplies(APIGatewayProxyRequest request, ILambdaContext context)
    {
        const string operation = SubmitAvailabilityRepliesLambda.Operation;
        const string completionEvent = operation + " COMPLETED";
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleAvailabilityReplies));
        var inParameters = GetInputParameters(request, includeQueryString: true);

        _observer.OnBusinessEvent(operation, context, inParameters);

        ExtractPlanningPathOrCreateResponseAndNotifyObserver(completionEvent, request, context, fromHere, inParameters,
            includeFixture: false, out var team, out _, out var pathErrorResponse);
        if (pathErrorResponse is not null)
            return pathErrorResponse;

        ExtractBodyOrCreateResponseAndNotifyObserver(completionEvent, context, request.Headers, request.Body, fromHere, inParameters,
            out AvailabilityRepliesBody? body, out var bodyErrorResponse, exactJsonContentType: true);
        if (body is null)
            return bodyErrorResponse!;

        var userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims,
            _matchPlanningUsesLocalTable ? request.Headers : null!);

        try
        {
            var handler = _submitAvailabilityRepliesLambda ?? throw new InvalidOperationException("Match Planning handlers are not configured.");
            var entries = body.Fixtures?.Select(entry =>
                entry is null ? null! : new AvailabilityReply(entry.ToWrite(), entry.Available)).ToArray();
            var results = await handler.HandleAsync(team, body.PlayerName, entries, userClaims, context);
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With(HttpStatusCode.OK));
            return CreateResponse(HttpStatusCode.OK, new { results = results.Select(MatchPlanningResultBody).ToArray() });
        }
        catch (ValidationException ex)
        {
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With(HttpStatusCode.BadRequest, ex.Message));
            return CreateResponse(HttpStatusCode.BadRequest, new { message = ex.Message, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleMatchLineup(APIGatewayProxyRequest request, ILambdaContext context)
    {
        const string operation = SetMatchLineupLambda.Operation;
        const string completionEvent = operation + " COMPLETED";
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleMatchLineup));
        var inParameters = GetInputParameters(request, includeQueryString: true);

        _observer.OnBusinessEvent(operation, context, inParameters);

        ExtractPlanningPathOrCreateResponseAndNotifyObserver(completionEvent, request, context, fromHere, inParameters,
            includeFixture: true, out var team, out var fixture, out var pathErrorResponse);
        if (pathErrorResponse is not null)
            return pathErrorResponse;

        ExtractBodyOrCreateResponseAndNotifyObserver(completionEvent, context, request.Headers, request.Body, fromHere, inParameters,
            out LineupBody? body, out var bodyErrorResponse, exactJsonContentType: true);
        if (body is null)
            return bodyErrorResponse!;

        var userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims,
            _matchPlanningUsesLocalTable ? request.Headers : null!);

        try
        {
            var handler = _setMatchLineupLambda ?? throw new InvalidOperationException("Match Planning handlers are not configured.");
            var command = new MatchLineupCommand(new(fixture!, body.MatchDateTime, body.ExpectedVersion), body.PlayerNames);
            var result = await handler.HandleAsync(team, command, userClaims, context);
            var response = MatchPlanningWriteResponse(result);
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With((HttpStatusCode)response.StatusCode));
            return response;
        }
        catch (ValidationException ex)
        {
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With(HttpStatusCode.BadRequest, ex.Message));
            return CreateResponse(HttpStatusCode.BadRequest, new { message = ex.Message, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleMatchKickoff(APIGatewayProxyRequest request, ILambdaContext context)
    {
        const string operation = UpdateMatchKickoffLambda.Operation;
        const string completionEvent = operation + " COMPLETED";
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleMatchKickoff));
        var inParameters = GetInputParameters(request, includeQueryString: true);

        _observer.OnBusinessEvent(operation, context, inParameters);

        ExtractPlanningPathOrCreateResponseAndNotifyObserver(completionEvent, request, context, fromHere, inParameters,
            includeFixture: true, out var team, out var fixture, out var pathErrorResponse);
        if (pathErrorResponse is not null)
            return pathErrorResponse;

        ExtractBodyOrCreateResponseAndNotifyObserver(completionEvent, context, request.Headers, request.Body, fromHere, inParameters,
            out KickoffBody? body, out var bodyErrorResponse, exactJsonContentType: true);
        if (body is null)
            return bodyErrorResponse!;

        var userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims,
            _matchPlanningUsesLocalTable ? request.Headers : null!);

        try
        {
            var handler = _updateMatchKickoffLambda ?? throw new InvalidOperationException("Match Planning handlers are not configured.");
            var command = new UpdateMatchKickoffCommand(fixture!, body.OldMatchDateTime, body.NewMatchDateTime, body.ExpectedVersion);
            var result = await handler.HandleAsync(team, command, userClaims, context);
            var response = MatchPlanningWriteResponse(result);
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With((HttpStatusCode)response.StatusCode));
            return response;
        }
        catch (ValidationException ex)
        {
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With(HttpStatusCode.BadRequest, ex.Message));
            return CreateResponse(HttpStatusCode.BadRequest, new { message = ex.Message, errors = ex.Errors });
        }
    }

    private async Task<APIGatewayProxyResponse> HandleDeleteMatchPlan(APIGatewayProxyRequest request, ILambdaContext context)
    {
        const string operation = DeleteMatchPlanLambda.Operation;
        const string completionEvent = operation + " COMPLETED";
        var fromHere = GetSource(nameof(ApiGatewayProxyHandler), nameof(HandleDeleteMatchPlan));
        var inParameters = GetInputParameters(request, includeQueryString: true);

        _observer.OnBusinessEvent(operation, context, inParameters);

        ExtractPlanningPathOrCreateResponseAndNotifyObserver(completionEvent, request, context, fromHere, inParameters,
            includeFixture: true, out var team, out var fixture, out var pathErrorResponse);
        if (pathErrorResponse is not null)
            return pathErrorResponse;

        var query = request.QueryStringParameters ?? new Dictionary<string, string>();
        if (!long.TryParse(GetParam(query, "old_match_date_time"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var oldKickoff))
            return InvalidMatchPlanningRequest(completionEvent, context, fromHere, inParameters,
                HttpStatusCode.BadRequest, "Query parameter 'old_match_date_time' must be a 64-bit integer.");
        if (!long.TryParse(GetParam(query, "expected_version"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var version))
            return InvalidMatchPlanningRequest(completionEvent, context, fromHere, inParameters,
                HttpStatusCode.BadRequest, "Query parameter 'expected_version' must be a 64-bit integer.");

        var userClaims = CognitoUsers.ExtractUserClaims(request.RequestContext?.Authorizer?.Claims,
            _matchPlanningUsesLocalTable ? request.Headers : null!);

        try
        {
            var handler = _deleteMatchPlanLambda ?? throw new InvalidOperationException("Match Planning handlers are not configured.");
            var command = new DeleteMatchPlanCommand(fixture!, oldKickoff, version);
            var result = await handler.HandleAsync(team, command, userClaims, context);
            var response = MatchPlanningWriteResponse(result);
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With((HttpStatusCode)response.StatusCode));
            return response;
        }
        catch (ValidationException ex)
        {
            _observer.OnRuntimeRegularEvent(completionEvent, fromHere, context, inParameters.With(HttpStatusCode.BadRequest, ex.Message));
            return CreateResponse(HttpStatusCode.BadRequest, new { message = ex.Message, errors = ex.Errors });
        }
    }

    private void ExtractPlanningPathOrCreateResponseAndNotifyObserver(
        string eventName, APIGatewayProxyRequest request, ILambdaContext context, Dictionary<string, string> fromHere,
        Dictionary<string, string> inParameters, bool includeFixture, out LeagueSeasonDivisionTeam team,
        out UniqueFixture? fixture, out APIGatewayProxyResponse? createdResponse)
    {
        var segments = NormalizePath(request.Path).Split('/');
        string? missingField = null;

        string ReadPathParameter(string name, int index)
        {
            var value = request.PathParameters?.TryGetValue(name, out var parameter) == true
                ? (_matchPlanningUsesLocalTable ? parameter : Uri.UnescapeDataString(parameter))
                : index < segments.Length ? Uri.UnescapeDataString(segments[index]) : null;
            if (string.IsNullOrWhiteSpace(value))
                missingField ??= name;
            return value ?? string.Empty;
        }

        team = new LeagueSeasonDivisionTeam(ReadPathParameter("league", 2), ReadPathParameter("season", 3),
            ReadPathParameter("division", 4), ReadPathParameter("team_name", 5));
        fixture = null;
        if (includeFixture && missingField is null)
        {
            var home = ReadPathParameter("home_team", 7);
            var away = ReadPathParameter("away_team", 8);
            var date = ReadPathParameter("fixture_date", 9);
            if (TryReadPlanningDate(date, out var parsedDate))
                fixture = new UniqueFixture(home, away, parsedDate);
        }

        createdResponse = null;
        if (missingField is not null)
            createdResponse = InvalidMatchPlanningRequest(eventName, context, fromHere, inParameters,
                HttpStatusCode.BadRequest, $"Missing path parameter '{missingField}'.");
        else if (includeFixture && fixture is null)
            createdResponse = InvalidMatchPlanningRequest(eventName, context, fromHere, inParameters,
                HttpStatusCode.BadRequest, "fixture_date must be a date in yyyyMMdd format.");
    }

    private APIGatewayProxyResponse InvalidMatchPlanningRequest(string eventName, ILambdaContext context,
        Dictionary<string, string> fromHere, Dictionary<string, string> inParameters, HttpStatusCode status, string message)
    {
        _observer.OnRuntimeIrregularEvent(eventName, fromHere, context, inParameters.With(status, message));
        return CreateResponse(status, new { message });
    }

    private APIGatewayProxyResponse MatchPlanningWriteResponse(MatchPlanningResult result) => result switch
    {
        MatchPlanningResult.Saved saved => CreateResponse(HttpStatusCode.OK,
            new { stored_match_date_time = saved.Lock.StoredMatchDateTime, version = saved.Lock.Version }),
        MatchPlanningResult.Deleted => CreateResponse(HttpStatusCode.NoContent),
        MatchPlanningResult.Conflict conflict => CreateResponse(HttpStatusCode.Conflict, MatchPlanningResultBody(conflict)),
        _ => throw new ArgumentOutOfRangeException(nameof(result))
    };

    private static object MatchPlanningResultBody(MatchPlanningResult result) => result switch
    {
        MatchPlanningResult.Saved saved => new
        {
            home_team = saved.Fixture.HomeTeam, away_team = saved.Fixture.AwayTeam, fixture_date = FormatPlanningDate(saved.Fixture.MatchDate),
            stored_match_date_time = saved.Lock.StoredMatchDateTime, version = saved.Lock.Version
        },
        MatchPlanningResult.NoOp noOp => new
        {
            home_team = noOp.Fixture.HomeTeam, away_team = noOp.Fixture.AwayTeam, fixture_date = FormatPlanningDate(noOp.Fixture.MatchDate),
            stored_match_date_time = noOp.Lock?.StoredMatchDateTime, version = noOp.Lock?.Version, code = "no_op"
        },
        MatchPlanningResult.Conflict conflict => new
        {
            home_team = conflict.Fixture.HomeTeam, away_team = conflict.Fixture.AwayTeam,
            fixture_date = FormatPlanningDate(conflict.Fixture.MatchDate), code = OptimisticLockConflict,
            current_fixture = conflict.CurrentFixture is { } fixture ? MatchPlanResponse(fixture) : null
        },
        _ => throw new ArgumentOutOfRangeException(nameof(result))
    };

    private static object MatchPlanResponse(StoredMatchPlan plan) => new
    {
        home_team = plan.Fixture.HomeTeam, away_team = plan.Fixture.AwayTeam,
        fixture_date = FormatPlanningDate(plan.Fixture.MatchDate), stored_match_date_time = plan.StoredMatchDateTime,
        version = plan.Version, availability_requested = plan.AvailabilityRequested, players_availability = plan.PlayersAvailability,
        match_lineup = plan.MatchLineup
    };

    private static bool TryReadPlanningDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, MatchPlanningDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static string FormatPlanningDate(DateOnly date) => date.ToString(MatchPlanningDateFormat, CultureInfo.InvariantCulture);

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

    private void ExtractBodyOrCreateResponseAndNotifyObserver<T>(string eventName, ILambdaContext context, IDictionary<string, string> headers, string body, Dictionary<string, string> fromHere, Dictionary<string, string> inParameters, out T? createRequest, out APIGatewayProxyResponse? createdResponse, bool exactJsonContentType = false)
        where T : class
    {
        if (!IsJsonContentType(headers, out var contentTypeErrorMessage, exactJsonContentType))
        {
            var responseStatusCode = HttpStatusCode.UnsupportedMediaType;
            var parameters = inParameters.With(responseStatusCode, contentTypeErrorMessage);
            if (!exactJsonContentType)
                parameters["Headers"] = JsonSerializer.Serialize(headers);

            _observer.OnRuntimeIrregularEvent(eventName, fromHere, context, parameters);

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

    private static bool IsJsonContentType(IDictionary<string, string>? headers, out string error, bool exactJsonContentType = false)
    {
        error = string.Empty;
        if (headers is null) { return true; }

        if (exactJsonContentType)
        {
            var contentType = headers.FirstOrDefault(header => header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;
            if (string.IsNullOrWhiteSpace(contentType) ||
                (MediaTypeHeaderValue.TryParse(contentType, out var parsed) &&
                 (string.Equals(parsed.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(parsed.MediaType, "text/json", StringComparison.OrdinalIgnoreCase))))
                return true;

            error = "Expected application/json.";
            return false;
        }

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

    private static string? GetMatchPlanningRoute(string? resource, string path)
    {
        if (!path.StartsWith("/match-planning/", StringComparison.Ordinal))
            return null;

        var route = resource?.StartsWith("/match-planning/", StringComparison.Ordinal) == true ? resource : path;
        return route.Split('/') switch
        {
            ["", "match-planning", _, _, _, _, "fixtures"] => "fixtures",
            ["", "match-planning", _, _, _, _, "fixtures", "requests"] => "requests",
            ["", "match-planning", _, _, _, _, "fixtures", "replies"] => "replies",
            ["", "match-planning", _, _, _, _, "fixtures", _, _, _] => "fixture",
            ["", "match-planning", _, _, _, _, "fixtures", _, _, _, "lineup"] => "lineup",
            ["", "match-planning", _, _, _, _, "fixtures", _, _, _, "match-date-time"] => "match-date-time",
            _ => null
        };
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

    private Dictionary<string, string> GetInputParameters(APIGatewayProxyRequest request, bool includeQueryString = false)
    {
        var parameters = new Dictionary<string, string>
        {
            ["RequestPath"] = request.Path ?? string.Empty,
            ["RequestBody"] = request.Body ?? string.Empty
        };
        if (includeQueryString && (request.QueryStringParameters is not null || request.HttpMethod == "DELETE"))
            parameters["QueryString"] = JsonSerializer.Serialize(request.QueryStringParameters);

        return parameters;
    }

    private sealed class AvailabilityRequestsBody
    {
        [JsonPropertyName("fixtures")]
        public required RequestEntry?[]? Fixtures { get; init; }
    }

    private sealed class AvailabilityRepliesBody
    {
        [JsonPropertyName("player_name")]
        public required string PlayerName { get; init; }

        [JsonPropertyName("fixtures")]
        public required ReplyEntry?[]? Fixtures { get; init; }
    }

    private class FixtureWriteBody
    {
        [JsonPropertyName("match_date_time")]
        public required long MatchDateTime { get; init; }

        [JsonPropertyName("expected_version")]
        public required long? ExpectedVersion { get; init; }

        [JsonPropertyName("home_team")]
        public required string HomeTeam { get; init; }

        [JsonPropertyName("away_team")]
        public required string AwayTeam { get; init; }

        [JsonPropertyName("fixture_date")]
        [JsonConverter(typeof(PlanningDateConverter))]
        public required DateOnly Date { get; init; }

        internal MatchPlanningWrite ToWrite() => new(new(HomeTeam, AwayTeam, Date), MatchDateTime, ExpectedVersion);
    }

    private sealed class RequestEntry : FixtureWriteBody
    {
        [JsonPropertyName("requested")]
        public required bool Requested { get; init; }
    }

    private sealed class ReplyEntry : FixtureWriteBody
    {
        [JsonPropertyName("availability")]
        public required bool Available { get; init; }
    }

    private sealed class LineupBody
    {
        [JsonPropertyName("match_date_time")]
        public required long MatchDateTime { get; init; }

        [JsonPropertyName("expected_version")]
        public required long? ExpectedVersion { get; init; }

        [JsonPropertyName("player_names")]
        public required string[] PlayerNames { get; init; }
    }

    private sealed class KickoffBody
    {
        [JsonPropertyName("old_match_date_time")]
        public required long OldMatchDateTime { get; init; }

        [JsonPropertyName("new_match_date_time")]
        public required long NewMatchDateTime { get; init; }

        [JsonPropertyName("expected_version")]
        public required long ExpectedVersion { get; init; }
    }

    private sealed class PlanningDateConverter : JsonConverter<DateOnly>
    {
        public override DateOnly Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && TryReadPlanningDate(reader.GetString(), out var date))
                return date;
            throw new JsonException("fixture_date must be a date in yyyyMMdd format.");
        }

        public override void Write(Utf8JsonWriter writer, DateOnly value, JsonSerializerOptions options) =>
            writer.WriteStringValue(FormatPlanningDate(value));
    }
}
