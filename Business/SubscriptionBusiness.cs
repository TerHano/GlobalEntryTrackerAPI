using Business.Dto;
using Business.Dto.Requests;
using Database.Entities;
using Database.Enums;
using Database.Repositories;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Service;
using Stripe;
using Stripe.Checkout;

namespace Business;

/// <summary>
///     Handles business logic for user subscriptions and Stripe integration.
/// </summary>
public class SubscriptionBusiness(
    UserCustomerRepository userCustomerRepository,
    StripeWebhookEventRepository stripeWebhookEventRepository,
    UserRoleRepository userRoleRepository,
    UserProfileRepository userProfileRepository,
    PlanOptionRepository planOptionRepository,
    RoleManager<RoleEntity> roleManager,
    UserRoleService userRoleService,
    IConfiguration configuration,
    ILogger<SubscriptionBusiness> logger)
{
    /// <summary>
    ///     Creates a Stripe Checkout session for a subscription payment.
    /// </summary>
    /// <param name="userId">User ID.</param>
    /// <param name="request">Checkout session request.</param>
    /// <returns>Stripe Checkout session URL.</returns>
    public async Task<string> GetSubscriptionPaymentUrl(string userId,
        CreateCheckoutSessionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.PriceId)) throw new Exception("Price Id is required");
        if (!IsAllowedRedirectUrl(request.SuccessUrl) || !IsAllowedRedirectUrl(request.CancelUrl))
            throw new Exception("Invalid checkout redirect URL.");

        var availablePlans = await planOptionRepository.GetAllPlanOptions();
        var selectedPlan = availablePlans.FirstOrDefault(x =>
            x.PriceId.Equals(request.PriceId, StringComparison.Ordinal));
        if (selectedPlan == null)
            throw new Exception("Requested price is not available.");

        var existingUserCustomer = await userCustomerRepository.GetCustomerDetailsForUser(userId);

        var options = new SessionCreateOptions
        {
            LineItems =
            [
                new SessionLineItemOptions
                {
                    Price = selectedPlan.PriceId,
                    Quantity = 1
                }
            ],

            Mode = "subscription",
            AllowPromotionCodes = true,
            SuccessUrl = request.SuccessUrl,
            CancelUrl = request.CancelUrl,
            Customer = existingUserCustomer?.CustomerId,
            ClientReferenceId = userId,
            Metadata = new Dictionary<string, string>
            {
                { "userId", userId }
            },
            SubscriptionData = new SessionSubscriptionDataOptions
            {
                Metadata = new Dictionary<string, string>
                {
                    { "userId", userId }
                }
            }
        };
        var service = new SessionService();
        var session = await service.CreateAsync(options);
        return session.Url;
    }

    /// <summary>
    ///     Gets the Stripe subscription management portal URL for a user.
    /// </summary>
    /// <param name="userId">User ID.</param>
    /// <param name="request">Management session request.</param>
    /// <returns>Stripe Billing Portal session URL.</returns>
    public async Task<string> GetSubscriptionManagementUrl(string userId,
        ManageSubscriptionSessionRequest request)
    {
        if (!IsAllowedRedirectUrl(request.ReturnUrl))
            throw new Exception("Invalid management return URL.");

        var userCustomer = await userCustomerRepository.GetCustomerDetailsForUser(userId);
        if (userCustomer == null)
            throw new NullReferenceException("User customer not found");
        var options = new Stripe.BillingPortal.SessionCreateOptions
        {
            Customer = userCustomer.CustomerId,
            ReturnUrl = request.ReturnUrl
        };
        var service = new Stripe.BillingPortal.SessionService();
        var session = await service.CreateAsync(options);
        return session.Url;
    }

    /// <summary>
    ///     Validates if a user has an active subscription and updates their role.
    /// </summary>
    /// <param name="userId">User ID.</param>
    /// <returns>True if the user has an active subscription; otherwise, false.</returns>
    public async Task<bool> ValidatePurchaseForUser(string userId)
    {
        var userCustomer = await userCustomerRepository.GetCustomerDetailsForUser(userId);
        if (userCustomer == null)
            return false;
        if (string.IsNullOrWhiteSpace(userCustomer.SubscriptionId))
            return false;
        var service = new SubscriptionService();
        var subscription = await service.GetAsync(userCustomer.SubscriptionId);
        //User has a valid and active subscription
        if (IsSubscriptionActive(subscription.Status))
        {
            await GrantSubscriberRole(userId);
            return true;
        }

        //User does not have a valid subscription
        return false;
    }

    /// <summary>
    ///     Retrieves subscription information for a user.
    /// </summary>
    /// <param name="userId">User ID.</param>
    /// <returns>User subscription DTO or null.</returns>
    public async Task<UserSubscriptionDto?> GetSubscriptionInformationForUser(string userId)
    {
        var freePlanInformation = new UserSubscriptionDto
        {
            ActiveBilledSubscription = false,
            PlanName = "Free",
            PlanPrice = 0,
            Currency = "USD",
            PlanInterval = "month",
            NextPaymentDate =
                null,
            IsEnding = false,
            CardLast4Digits = null,
            CardBrand = null
        };

        var friendsAndFamilyPlan = new UserSubscriptionDto
        {
            ActiveBilledSubscription = true,
            PlanName = "Friends & Family",
            PlanPrice = 0,
            Currency = "USD",
            PlanInterval = "month",
            NextPaymentDate =
                null,
            IsEnding = false,
            CardLast4Digits = null,
            CardBrand = null
        };

        var userRoles = await userRoleRepository.GetUserRoleByUserId(userId);
        if (userRoles.Any(x => x.Code == Role.FriendsFamily.GetCode()))
            return friendsAndFamilyPlan;
        var userCustomer = await userCustomerRepository.GetCustomerDetailsForUser(userId);
        if (userCustomer == null)
            return freePlanInformation;
        if (string.IsNullOrWhiteSpace(userCustomer.SubscriptionId))
            return freePlanInformation;
        var service = new SubscriptionService();
        var subscription = await service.GetAsync(userCustomer.SubscriptionId);
        var paymentId = subscription.DefaultPaymentMethodId;

        //If paymentId is null, grab from Customer
        if (paymentId == null)
        {
            var customerService = new CustomerService();
            var customer = await customerService.GetAsync(userCustomer.CustomerId);
            paymentId = customer.InvoiceSettings.DefaultPaymentMethodId;
        }

        Task<PaymentMethod?> paymentMethodAsync;

        if (paymentId == null)
        {
            paymentMethodAsync = Task.FromResult<PaymentMethod?>(null);
        }
        else
        {
            var paymentService = new PaymentMethodService();
            paymentMethodAsync = paymentService.GetAsync(paymentId);
        }

        var latestSubscriptionItem = subscription.Items.Data.FirstOrDefault();
        if (latestSubscriptionItem == null)
            throw new NullReferenceException("Subscription item not found");

        var subscriptionEndDate =
            subscription.CancelAt.HasValue
                ? DateOnly.FromDateTime(subscription.CancelAt.Value).AddDays(1)
                : DateOnly.FromDateTime(latestSubscriptionItem.CurrentPeriodEnd).AddDays(1);


        var paymentMethod = await paymentMethodAsync;
        var card = paymentMethod?.Card;

        //Get Product Info
        var productService = new ProductService();
        var product = await productService.GetAsync(latestSubscriptionItem.Plan.ProductId);
        if (product == null)
            throw new NullReferenceException("Product not found");
        //Get Product Metadata
        var subssciptionStatus = subscription.Status;
        if (subssciptionStatus.Equals("canceled")) return freePlanInformation;

        var userSubscription = new UserSubscriptionDto
        {
            ActiveBilledSubscription = subssciptionStatus == "active",
            PlanName = product.Name,
            PlanPrice = latestSubscriptionItem.Price.UnitAmount ?? 0,
            Currency = latestSubscriptionItem.Price.Currency,
            PlanInterval = latestSubscriptionItem.Price.Recurring.Interval,
            NextPaymentDate =
                subscriptionEndDate,
            IsEnding = subscription.CanceledAt != null,
            CardLast4Digits = card?.Last4,
            CardBrand = card?.Brand
        };
        return userSubscription;
    }

    /// <summary>
    ///     Handles Stripe webhook events for subscription creation and deletion.
    /// </summary>
    /// <param name="stripeSignature">Stripe signature header.</param>
    /// <param name="jsonBody">Raw JSON body of the webhook event.</param>
    public async Task HandleStripeWebhookEvents(string stripeSignature,
        string jsonBody)
    {
        var stripeWebhookSecret =
            configuration["Stripe:Webhook_Secret"];

        if (string.IsNullOrWhiteSpace(stripeWebhookSecret))
            throw new ApplicationException("Stripe webhook secret is missing.");

        string? stripeEventId = null;

        //Get request body
        try
        {
            var stripeEvent =
                EventUtility.ConstructEvent(jsonBody, stripeSignature, stripeWebhookSecret);

            stripeEventId = stripeEvent.Id;
            if (string.IsNullOrWhiteSpace(stripeEventId))
                throw new ApplicationException("Stripe webhook event id is missing.");

            var isNewEvent = await stripeWebhookEventRepository.TryStartProcessing(
                stripeEventId,
                stripeEvent.Type);
            if (!isNewEvent)
            {
                logger.LogInformation(
                    "Duplicate Stripe webhook event ignored: {StripeEventId} ({StripeEventType})",
                    stripeEventId,
                    stripeEvent.Type);
                return;
            }

            switch (stripeEvent.Type)
            {
                case EventTypes.CustomerSubscriptionUpdated:
                {
                    if (stripeEvent.Data.Object is not Subscription subscriptionEvent)
                    {
                        logger.LogError("Subscription event is null");
                        throw new NullReferenceException("Subscription event is null");
                    }

                    var userId = await ResolveUserId(subscriptionEvent);
                    if (string.IsNullOrWhiteSpace(userId))
                    {
                        logger.LogWarning(
                            "UserId not found while processing subscription updated event");
                        break;
                    }

                    await userCustomerRepository.AddEditUserCustomer(new UserCustomerEntity
                    {
                        UserId = userId,
                        SubscriptionId = subscriptionEvent.Id,
                        CustomerId = subscriptionEvent.CustomerId
                    });

                    if (IsSubscriptionActive(subscriptionEvent.Status))
                        await ActivateSubscriptionForUser(userId);
                    else
                        await RevokeSubscriberRole(userId);

                    break;
                }
                case EventTypes.CheckoutSessionCompleted:
                {
                    if (stripeEvent.Data.Object is not Session checkoutSession)
                    {
                        logger.LogError("Checkout session event is null");
                        throw new NullReferenceException("Checkout session event is null");
                    }

                    var userId = ResolveUserId(checkoutSession);
                    if (string.IsNullOrWhiteSpace(userId))
                    {
                        logger.LogWarning(
                            "UserId not found while processing checkout.session.completed event");
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(checkoutSession.CustomerId) &&
                        !string.IsNullOrWhiteSpace(checkoutSession.SubscriptionId))
                        await userCustomerRepository.AddEditUserCustomer(new UserCustomerEntity
                        {
                            UserId = userId,
                            CustomerId = checkoutSession.CustomerId,
                            SubscriptionId = checkoutSession.SubscriptionId
                        });

                    if (checkoutSession.PaymentStatus == "paid")
                        await ActivateSubscriptionForUser(userId);

                    break;
                }
                case EventTypes.InvoicePaid:
                {
                    if (stripeEvent.Data.Object is not Invoice invoice)
                    {
                        logger.LogError("Invoice event is null");
                        throw new NullReferenceException("Invoice event is null");
                    }

                    // Skip the initial invoice on a new subscription — checkout.session.completed
                    // already handles that case. Processing both simultaneously is what causes the
                    // duplicate key race condition on AspNetUserRoles.
                    if (invoice.BillingReason == "subscription_create")
                    {
                        logger.LogInformation(
                            "Skipping invoice.paid for new subscription (billing_reason=subscription_create) — handled by checkout.session.completed");
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(invoice.CustomerId))
                    {
                        logger.LogWarning("Invoice paid event does not include a customer id");
                        break;
                    }

                    var userCustomer =
                        await userCustomerRepository.GetCustomerDetailsForCustomerId(
                            invoice.CustomerId);
                    if (userCustomer == null)
                    {
                        logger.LogWarning("User customer mapping not found for invoice paid event");
                        break;
                    }

                    await ActivateSubscriptionForUser(userCustomer.UserId);
                    break;
                }
                case EventTypes.InvoicePaymentFailed:
                {
                    if (stripeEvent.Data.Object is not Invoice invoice)
                    {
                        logger.LogError("Invoice event is null");
                        throw new NullReferenceException("Invoice event is null");
                    }

                    logger.LogWarning("Invoice payment failed for customer {CustomerId}",
                        invoice.CustomerId);

                    if (string.IsNullOrWhiteSpace(invoice.CustomerId)) break;

                    var userCustomer =
                        await userCustomerRepository.GetCustomerDetailsForCustomerId(
                            invoice.CustomerId);
                    if (userCustomer == null) break;

                    await RevokeSubscriberRole(userCustomer.UserId);
                    break;
                }
                case EventTypes.CustomerSubscriptionDeleted:
                {
                    if (stripeEvent.Data.Object is not Subscription subscriptionEvent)
                    {
                        logger.LogError("Subscription event is null");
                        throw new NullReferenceException("Subscription event is null");
                    }

                    var userId = await ResolveUserId(subscriptionEvent);
                    if (string.IsNullOrWhiteSpace(userId))
                    {
                        logger.LogWarning(
                            "UserId not found while processing subscription deleted event");
                        break;
                    }

                    await RevokeSubscriberRole(userId);

                    var deletedUserCustomer =
                        await userCustomerRepository.GetCustomerDetailsForUser(userId);
                    if (deletedUserCustomer != null)
                        await userCustomerRepository.AddEditUserCustomer(new UserCustomerEntity
                        {
                            UserId = userId,
                            CustomerId = deletedUserCustomer.CustomerId,
                            SubscriptionId = null
                        });

                    break;
                }
                default:
                {
                    logger.LogInformation("Unhandled Stripe event type {StripeEventType}",
                        stripeEvent.Type);
                    break;
                }
            }

            await stripeWebhookEventRepository.MarkProcessed(stripeEventId);
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(stripeEventId))
                try
                {
                    await stripeWebhookEventRepository.ReleaseProcessingLock(stripeEventId);
                }
                catch (Exception lockReleaseException)
                {
                    logger.LogWarning(lockReleaseException,
                        "Failed to release Stripe webhook processing lock for event {StripeEventId}",
                        stripeEventId);
                }

            logger.LogError(ex, "Error processing Stripe webhook event");
            throw new ApplicationException(
                "Error processing subscription event, please try again later");
        }
    }

    private async Task ActivateSubscriptionForUser(string userId)
    {
        if (!await GrantSubscriberRole(userId)) return;

        var user = await userProfileRepository.GetUserProfileById(userId, true);
        if (user == null)
        {
            logger.LogWarning("User profile not found for user id {UserId}", userId);
            return;
        }

        // Shorten the cooldown to the Subscriber interval straight away. Persist only that column:
        // the profile carries its User/roles graph, which UpdateUserProfile would write back too.
        var roles = roleManager.Roles.ToList();
        userRoleService.UpdateNextNotificationTimeForUser(user, roles);
        await userProfileRepository.UpdateNextNotificationTimes([user]);
    }

    private async Task<string?> ResolveUserId(Subscription subscription)
    {
        if (subscription.Metadata != null &&
            subscription.Metadata.TryGetValue("userId", out var metadataUserId) &&
            !string.IsNullOrWhiteSpace(metadataUserId))
            return metadataUserId;

        if (!string.IsNullOrWhiteSpace(subscription.CustomerId))
        {
            var existingUserCustomer =
                await userCustomerRepository.GetCustomerDetailsForCustomerId(
                    subscription.CustomerId);
            if (existingUserCustomer != null)
                return existingUserCustomer.UserId;
        }

        if (!string.IsNullOrWhiteSpace(subscription.Id))
        {
            var existingUserCustomer =
                await userCustomerRepository.GetCustomerDetailsForSubscriptionId(subscription.Id);
            if (existingUserCustomer != null)
                return existingUserCustomer.UserId;
        }

        return null;
    }

    private static string? ResolveUserId(Session checkoutSession)
    {
        if (checkoutSession.Metadata != null &&
            checkoutSession.Metadata.TryGetValue("userId", out var metadataUserId) &&
            !string.IsNullOrWhiteSpace(metadataUserId))
            return metadataUserId;

        return string.IsNullOrWhiteSpace(checkoutSession.ClientReferenceId)
            ? null
            : checkoutSession.ClientReferenceId;
    }

    private static bool IsSubscriptionActive(string subscriptionStatus)
    {
        return subscriptionStatus.Equals("active", StringComparison.OrdinalIgnoreCase) ||
               subscriptionStatus.Equals("trialing", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAllowedRedirectUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var redirectUri))
            return false;

        var allowedOrigins = configuration.GetValue<string>("Allowed_Origins")
            ?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        if (allowedOrigins == null || allowedOrigins.Length == 0)
            return false;

        return allowedOrigins.Any(origin =>
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
                return false;

            return originUri.Scheme.Equals(redirectUri.Scheme,
                       StringComparison.OrdinalIgnoreCase) &&
                   originUri.Host.Equals(redirectUri.Host, StringComparison.OrdinalIgnoreCase) &&
                   originUri.Port == redirectUri.Port;
        });
    }

    public async Task GrantSubscriptionToUser(GrantSubscriptionRequest request)
    {
        try
        {
            var user = await userProfileRepository.GetUserProfileById(request.UserId);
            if (user == null)
                throw new NullReferenceException($"User not found for userId: {request.UserId}");

            // Check if customer already exists
            var existingUserCustomer =
                await userCustomerRepository.GetCustomerDetailsForUser(request.UserId);

            string customerId;
            if (existingUserCustomer != null)
            {
                logger.LogInformation("Using existing customer {CustomerId} for user {UserId}",
                    existingUserCustomer.CustomerId, request.UserId);
                customerId = existingUserCustomer.CustomerId;
            }
            else
            {
                logger.LogInformation("Creating new customer for user {UserId} with email {Email}",
                    request.UserId, user.Email);
                var customerService = new CustomerService();
                var customer = await customerService.CreateAsync(
                    new CustomerCreateOptions
                    {
                        Email = user.Email,
                        Name = user.FirstName + " " + user.LastName
                    });
                if (customer == null)
                    throw new NullReferenceException(
                        "Customer creation failed - Stripe returned null");
                customerId = customer.Id;
                logger.LogInformation("Customer created successfully: {CustomerId}", customerId);

                // Save the customer to database immediately to prevent duplicate customers if subscription creation fails
                await userCustomerRepository.AddEditUserCustomer(new UserCustomerEntity
                {
                    UserId = request.UserId,
                    CustomerId = customerId
                });
                logger.LogInformation("Customer {CustomerId} saved to database for user {UserId}",
                    customerId, request.UserId);
            }

            logger.LogInformation(
                "Creating subscription for customer {CustomerId} with price {PriceId} and user {UserId}",
                customerId, request.PriceId, request.UserId);

            var couponId = configuration["Stripe:Admin_Grant_Coupon_Id"];
            if (string.IsNullOrWhiteSpace(couponId))
                throw new InvalidOperationException("Admin grant coupon id is missing.");

            var subscriptionService = new SubscriptionService();
            var subscription = await subscriptionService.CreateAsync(
                new SubscriptionCreateOptions
                {
                    Customer = customerId,
                    Items =
                    [
                        new SubscriptionItemOptions { Price = request.PriceId }
                    ],
                    Discounts =
                    [
                        new SubscriptionDiscountOptions { Coupon = couponId }
                    ],
                    Metadata = new Dictionary<string, string>
                    {
                        { "userId", request.UserId }
                    }
                });

            if (subscription == null)
            {
                logger.LogError(
                    "Subscription creation returned null. Details: CustomerId={CustomerId}, PriceId={PriceId}, UserId={UserId}",
                    customerId, request.PriceId, request.UserId);
                throw new NullReferenceException(
                    $"Subscription creation failed - Stripe returned null. CustomerId: {customerId}, PriceId: {request.PriceId}");
            }

            logger.LogInformation("Subscription created successfully: {SubscriptionId}",
                subscription.Id);

            await userCustomerRepository.AddEditUserCustomer(new UserCustomerEntity
            {
                UserId = request.UserId,
                CustomerId = customerId,
                SubscriptionId = subscription.Id
            });
            logger.LogInformation(
                "Subscription {SubscriptionId} saved to database for user {UserId}",
                subscription.Id, request.UserId);

            if (IsSubscriptionActive(subscription.Status))
            {
                // Do not activate directly here — the webhook (customer.subscription.updated)
                // will fire and handle activation. Activating here AND in the webhook simultaneously
                // is a second source of the duplicate key race condition on AspNetUserRoles.
                logger.LogInformation(
                    "Subscription {SubscriptionId} is active for user {UserId} — role will be activated via webhook",
                    subscription.Id, request.UserId);
            }
            else
            {
                logger.LogWarning(
                    "Subscription {SubscriptionId} created with non-active status '{Status}', role not activated",
                    subscription.Id, subscription.Status);
            }
        }
        catch (StripeException ex)
        {
            logger.LogError(ex,
                "Stripe API error when creating subscription. Error Description: {ErrorDescription}, Message: {Message}, Code: {Code}",
                ex.StripeError?.ErrorDescription, ex.Message, ex.StripeError?.Code);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error when creating subscription for user {UserId}",
                request.UserId);
            throw;
        }
    }

    public async Task DowngradeUserToFree(string userId)
    {
        var userCustomer = await userCustomerRepository.GetCustomerDetailsForUser(userId);

        if (userCustomer != null && !string.IsNullOrWhiteSpace(userCustomer.SubscriptionId))
        {
            logger.LogInformation(
                "Cancelling Stripe subscription {SubscriptionId} for user {UserId}",
                userCustomer.SubscriptionId, userId);

            try
            {
                var subscriptionService = new SubscriptionService();
                await subscriptionService.CancelAsync(userCustomer.SubscriptionId);
            }
            catch (StripeException ex)
            {
                logger.LogError(ex,
                    "Stripe API error when cancelling subscription {SubscriptionId} for user {UserId}",
                    userCustomer.SubscriptionId, userId);
                throw;
            }

            // Clear the subscription ID — the user no longer has an active subscription
            await userCustomerRepository.AddEditUserCustomer(new UserCustomerEntity
            {
                UserId = userId,
                CustomerId = userCustomer.CustomerId,
                SubscriptionId = null
            });
        }
        else
        {
            logger.LogInformation(
                "No active Stripe subscription found for user {UserId} — skipping cancellation",
                userId);
        }

        // The CustomerSubscriptionDeleted webhook will also fire, but set Free here so the
        // downgrade is immediate. This is an explicit admin action, so it replaces any role.
        await userRoleRepository.AddEditRoleForUser(userId, Role.Free);

        logger.LogInformation("User {UserId} has been downgraded to Free", userId);
    }

    public async Task<SyncSubscriptionRolesResult> SyncAllUserSubscriptionRoles()
    {
        var userIds = await userProfileRepository.GetAllUserIds();
        var total = 0;
        var active = 0;
        var free = 0;

        foreach (var userId in userIds)
        {
            total++;
            if (await SyncUserSubscriptionRole(userId))
                active++;
            else
                free++;
        }

        return new SyncSubscriptionRolesResult
        {
            TotalUsers = total,
            ActiveSubscriptions = active,
            FreeUsers = free
        };
    }

    public async Task<bool> SyncUserSubscriptionRole(string userId)
    {
        var userRoles = await userRoleRepository.GetUserRoleByUserId(userId);
        // Admin and Friends & Family are granted by hand, not by Stripe. Reconciliation must never
        // replace them (users hold exactly one role, so assigning Free/Subscriber would wipe them).
        var isPrivileged = IsPrivileged(userRoles);

        var userCustomer = await userCustomerRepository.GetCustomerDetailsForUser(userId);
        if (userCustomer == null || string.IsNullOrWhiteSpace(userCustomer.SubscriptionId))
        {
            if (!isPrivileged)
                await userRoleRepository.AddEditRoleForUser(userId, Role.Free);
            return false;
        }

        var subscriptionService = new SubscriptionService();
        Subscription? subscription;
        try
        {
            subscription = await subscriptionService.GetAsync(userCustomer.SubscriptionId);
        }
        catch (StripeException ex)
        {
            // Could be a transient outage or rate limit: don't demote a paying user because Stripe
            // was unreachable. Only repair users who have no role at all.
            logger.LogError(ex, "Stripe API error when syncing subscription role for user {UserId}", userId);
            if (userRoles.Count == 0)
                await userRoleRepository.AddEditRoleForUser(userId, Role.Free);
            return false;
        }

        if (subscription == null)
        {
            logger.LogWarning("Stripe subscription not found for user {UserId}", userId);
            if (!isPrivileged)
                await userRoleRepository.AddEditRoleForUser(userId, Role.Free);
            return false;
        }

        if (IsSubscriptionActive(subscription.Status))
        {
            if (!isPrivileged)
                await userRoleRepository.AddEditRoleForUser(userId, Role.Subscriber);
            return true;
        }

        if (!isPrivileged)
            await userRoleRepository.AddEditRoleForUser(userId, Role.Free);
        return false;
    }

    private static bool IsPrivileged(IEnumerable<RoleEntity> roles)
    {
        return roles.Any(x =>
            string.Equals(x.Code, Role.Admin.GetCode(), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(x.Code, Role.FriendsFamily.GetCode(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Makes the user a Subscriber, unless they hold a hand-granted role (Admin, Friends &amp;
    ///     Family) that already outranks it. Users hold exactly one role, so assigning Subscriber
    ///     would otherwise strip those.
    /// </summary>
    /// <returns>True if the role was set to Subscriber.</returns>
    private async Task<bool> GrantSubscriberRole(string userId)
    {
        var roles = await userRoleRepository.GetUserRoleByUserId(userId);
        if (IsPrivileged(roles))
        {
            logger.LogInformation(
                "User {UserId} has a privileged role; not replacing it with Subscriber", userId);
            return false;
        }

        await userRoleRepository.AddEditRoleForUser(userId, Role.Subscriber);
        return true;
    }

    /// <summary>
    ///     Moves a Subscriber back to Free when their subscription lapses. Other roles are left
    ///     alone. Never leaves the user without a role, which breaks tracker limits and alerts.
    /// </summary>
    private async Task RevokeSubscriberRole(string userId)
    {
        var roles = await userRoleRepository.GetUserRoleByUserId(userId);
        var isSubscriber = roles.Any(x =>
            string.Equals(x.Code, Role.Subscriber.GetCode(), StringComparison.OrdinalIgnoreCase));
        if (!isSubscriber && roles.Count > 0) return;

        await userRoleRepository.AddEditRoleForUser(userId, Role.Free);
    }
}