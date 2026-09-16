using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Api.Controllers.UpdateConfig;

[ApiController]
[Route("api/update-config")]
public class UpdateConfigController(DavDatabaseClient dbClient, ConfigManager configManager) : BaseApiController
{
    private async Task<UpdateConfigResponse> UpdateConfig(UpdateConfigRequest request)
    {
        NormalizeAutomaticUsenetSettings(request.ConfigItems);
        ConfigUpdateValidator.Validate(request.ConfigItems);
        var healthSettings = request.ConfigItems.ToDictionary(x => x.ConfigName, x => x.ConfigValue);
        string HealthValue(string key, string fallback) => healthSettings.GetValueOrDefault(key)
            ?? configManager.GetConfigValue(key) ?? fallback;
        if (bool.Parse(HealthValue("repair.window.enabled", "false"))
            && HealthValue("repair.window.start", "01:00") == HealthValue("repair.window.end", "07:00"))
            throw new Microsoft.AspNetCore.Http.BadHttpRequestException("Health-check window start and end must differ. Disable the window to allow all hours.");
        // 1. Retrieve all ConfigItems from the database that match the ConfigNames in the request
        var configNames = request.ConfigItems.Select(x => x.ConfigName).ToHashSet();
        var existingItems = await dbClient.Ctx.ConfigItems
            .Where(c => configNames.Contains(c.ConfigName))
            .ToListAsync(HttpContext.RequestAborted).ConfigureAwait(false);

        // 2. Split the items into those that need to be updated and those that need to be inserted
        var existingItemsDict = existingItems.ToDictionary(i => i.ConfigName);
        var itemsToUpdate = new List<ConfigItem>();
        var itemsToInsert = new List<ConfigItem>();
        foreach (var item in request.ConfigItems)
        {
            if (existingItemsDict.TryGetValue(item.ConfigName, out ConfigItem? existingItem))
            {
                if (string.Equals(existingItem.ConfigValue, item.ConfigValue, StringComparison.Ordinal))
                    continue;
                existingItem.ConfigValue = item.ConfigValue;
                itemsToUpdate.Add(existingItem);
            }
            else
            {
                itemsToInsert.Add(item);
            }
        }

        // 3. Perform bulk insert and bulk update
        dbClient.Ctx.ConfigItems.AddRange(itemsToInsert);
        dbClient.Ctx.ConfigItems.UpdateRange(itemsToUpdate);

        // 4. Save changes in one call
        await dbClient.Ctx.SaveChangesAsync(HttpContext.RequestAborted).ConfigureAwait(false);

        // 5. Reconcile the in-memory config from the accepted request, even when
        // the database already held the requested value. This repairs any
        // runtime/persistence divergence without requiring an application restart.
        ReconcileRuntimeConfig(configManager, request.ConfigItems);

        // return
        return new UpdateConfigResponse { Status = true };
    }

    internal static void ReconcileRuntimeConfig(
        ConfigManager configManager,
        List<ConfigItem> acceptedItems) =>
        configManager.UpdateValues(acceptedItems);

    internal static void NormalizeAutomaticUsenetSettings(List<ConfigItem> items)
    {
        foreach (var item in items)
        {
            if (item.ConfigName is "usenet.max-queue-connections"
                    or "usenet.warm-validation-concurrency"
                    or "usenet.pipelining.health.lanes")
                item.ConfigValue = "";
            else if (item.ConfigName == "usenet.pipelining.health.provider-qualification.enabled")
                item.ConfigValue = "true";
        }
    }

    protected override async Task<IActionResult> HandleRequest()
    {
        var request = new UpdateConfigRequest(HttpContext);
        var response = await UpdateConfig(request).ConfigureAwait(false);
        return Ok(response);
    }
}
