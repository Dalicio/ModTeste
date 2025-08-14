// -----------------------------------------------------------------------------
// AliasModDynamic.cs — "Option A" implementation
// Generates one VCF [Command] per alias via Reflection.Emit at runtime.
// -----------------------------------------------------------------------------
// Target Framework : .NET 6   |   VRising 1.1 (Oakveil) server‑side
// Dependencies     :
//   • BepInEx.Core + BepInEx.Unity.IL2CPP 6.0.0‑be.733
//   • VampireCommandFramework ≥ 0.10.0
//   • VAMP 1.x  (services/helpers)
// -----------------------------------------------------------------------------
#nullable enable
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using ProjectM;                     // VWorld etc.
using ProjectM.Network;
using Steamworks;
using Stunlock.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using System.Text.Json.Serialization;
using Unity.Entities;
using VAMP.Models;
using VAMP.Services;
using VAMP.Structs;
using VAMP.Utilities;
using VampireCommandFramework;
using VampireCommandFramework.Registry;
using VampireCommandFramework.Breadstone;
using Unity.Collections;
using UnityEngine;
using System.Linq;

internal static class WorldHelper
{
    public static World Server
    {
        get
        {
            foreach (var w in Unity.Entities.World.All)
                if (w.Name == "Server")
                    return w;

            throw new System.Exception("Server world not found.");
        }
    }

}
internal static class InventoryHelper
{
    public static bool RemoveItem(Entity character, PrefabGUID prefab, int amount)
    {
        var world = WorldHelper.Server;
        var em = world.EntityManager;

        // resolve inventário principal
        Entity inv;
        if (!InventoryUtilities.TryGetMainInventoryEntity<EntityManager>(em, character, out inv))
            return false;          // personagem sem inventário

        // chamada com 5 parâmetros (último = destroyItem)
        return InventoryUtilitiesServer.TryRemoveItem(
           em,
           inv,
           prefab,   // StunlockCore.PrefabGUID  (correto aqui)
           amount);  // não há parâmetro destroyItem nessa build
    }
}
internal static class NameHelper
{
    public static string GetItemName(PrefabGUID guid)
    {
        var world = WorldHelper.Server;
        var gameData = world.GetExistingSystemManaged<GameDataSystem>();
        if (gameData.ItemHashLookupMap.TryGetValue(guid.Value, out var itemData))
?            return itemData.ItemName.ToString();   // já vem traduzido

        return guid.Value.ToString(); // fallback
    }
}

namespace AliasMod.Dynamic
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInDependency("deca.vampirecommandframework", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("VAMP", BepInDependency.DependencyFlags.HardDependency)]
    public sealed class AliasModDynamic : BasePlugin
    {
        public const string PluginGuid = "fabricio.alias.dynamic";
        public const string PluginName = "Alias Mod Dynamic";
        public const string PluginVersion = "0.1.0";

        // ---------------------------------------------------------------------
        // Config paths & data
        // ---------------------------------------------------------------------
        private static readonly string ConfigPath = Path.Combine(Paths.ConfigPath, "AliasMod", "Aliases.json");
        private static AliasConfig _config = new();

        public override void Load()
        {
            EnsureConfigFile();
            LoadConfig();

            // Cria assembly dinâmico com um comando por alias e registra no VCF
            RegisterDynamicAliasCommands();

            Log.LogInfo($"[AliasModDynamic] Loaded {_config.Aliases.Count} aliases.");
        }

        // ---------------------------------------------------------------------
        // Reflection.Emit core
        // ---------------------------------------------------------------------
        private void RegisterDynamicAliasCommands()
        {
            var asmName = new AssemblyName("AliasMod.DynamicRuntime");
            var asm = AssemblyBuilder.DefineDynamicAssembly(asmName, AssemblyBuilderAccess.Run);
            var module = asm.DefineDynamicModule("aliases");

            foreach (var alias in _config.Aliases)
            {
                // Tipo público, selado, abstrato (static holder)
                var tb = module.DefineType($"Alias_{alias.Alias}", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract);

                // Método estático: void Cmd(CommandContext ctx, params string[] rest)
                var mb = tb.DefineMethod("Cmd",
                                          MethodAttributes.Public | MethodAttributes.Static,
                                          typeof(void),
                                          new[] { typeof(ChatCommandContext), typeof(string[]) });
                mb.DefineParameter(1, ParameterAttributes.None, "ctx");
                mb.DefineParameter(2, ParameterAttributes.None, "rest");

                // Atributo [Command("alias", Description = "…", RequireAdmin = X)]
                var commandCtor = typeof(CommandAttribute).GetConstructor(new[] {
                    typeof(string),  // name
                    typeof(string),  // shortHand
                    typeof(string),  // usage
                    typeof(string),  // description
                    typeof(string),  // id
                    typeof(bool)     // adminOnly
                    });

                var cab = new CustomAttributeBuilder(
                    commandCtor!,
                    new object[] { alias.Alias, null, null,
                   $"Alias for: {alias.Exec}",
                   null,
                   alias.AdminOnly } // flag de admin
                );
                mb.SetCustomAttribute(cab);


                // Corpo do método => chama helper estático para lógica real
                var il = mb.GetILGenerator();

                // call AliasMod.Dynamic.AliasRuntime.Exec(aliasIndex, ctx, rest)
                il.Emit(OpCodes.Ldc_I4, _config.Aliases.IndexOf(alias));  // alias index
                il.Emit(OpCodes.Ldarg_0); // ctx
                il.Emit(OpCodes.Ldarg_1); // rest
                il.Emit(OpCodes.Call, typeof(AliasRuntime).GetMethod(nameof(AliasRuntime.Exec))!);
                il.Emit(OpCodes.Ret);

                var dynType = tb.CreateType();

                // Registro no VCF
                CommandRegistry.RegisterCommandType(dynType);
            }
        }

        // ---------------------------------------------------------------------
        // Execução runtime compartilhada (evita gerar IL complicado)
        // ---------------------------------------------------------------------
        public static class AliasRuntime
        {
            public static void Exec(int aliasIndex, ChatCommandContext ctx, string[] rest)
            {
                var alias = _config.Aliases[aliasIndex];

                // Permissão já coberta via RequireAdmin; checa custo
                if (!PayCost(ctx, alias)) return;

                // Substitui placeholders
                string cmd = alias.Exec.Replace("{player}", ctx.Name);
                if (rest.Length > 0)
                    cmd = cmd.Replace("{arg}", string.Join(" ", rest));

                // Finge envio de chat
                ChatUtil.ForgeMessage(ctx.User, cmd, ChatMessageType.Global);
            }
        }

        // ---------------------------------------------------------------------
        // Item‑cost helpers
        // ---------------------------------------------------------------------
        private static bool PayCost(ChatCommandContext ctx, AliasDefinition alias)
        {
            // Sem custo? libera
            if (alias.Cost == null || alias.Cost.Amount == 0)
                return true;

            // 1 — localizar o Player pelo SteamID do usuário
            if (!PlayerService.TryFindBySteam(ctx.User.PlatformId, out Player player))
            {
                ChatUtil.SystemSendUser(ctx.User, "❌ Player not found.");
                return false;
            }

            // 2 — entidade do personagem vivo
            Entity entity = player.Character;          // <- propriedade existente

            // 3 — remover o item; aborta se faltar
            bool ok = InventoryHelper.RemoveItem(
              entity,
              alias.Cost.PrefabGuid,
              alias.Cost.Amount);

            if (!ok)
            {
                ChatUtil.SystemSendUser(
                    ctx.User,
                    $"✘ You need {alias.Cost.Amount} of item {alias.Cost.PrefabGuid}.");
                return false;          // custo não pago
            }

            return true;               // custo pago
        }
        // ---------------------------------------------------------------------
        // Config (JSON via System.Text.Json)
        // ---------------------------------------------------------------------
        private static void EnsureConfigFile()
        {
            if (File.Exists(ConfigPath)) return;

            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);

            var sample = new AliasConfig
            {
                Aliases = new()
                {
                    new AliasDefinition
                    {
                        Alias      = "buffspeed",
                        Exec       = ".buff 476186894 {player}",
                        AdminOnly  = false,
                        Cost       = new ItemCost { PrefabGuid = -12345678, Amount = 1 }
                    }
                }
            };

            var json = JsonSerializer.Serialize(sample, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigPath, json);
        }

        private static void LoadConfig()
        {
            var json = File.ReadAllText(ConfigPath);
            _config = JsonSerializer.Deserialize<AliasConfig>(json) ?? new AliasConfig();
        }

        // ---------------------------------------------------------------------
        // Modelos
        // ---------------------------------------------------------------------
        public class AliasConfig
        {
            [JsonPropertyName("Aliases")] public List<AliasDefinition> Aliases { get; set; } = new();
        }

        public class AliasDefinition
        {
            [JsonPropertyName("Alias")] public string Alias { get; set; } = null!; // ex.: "buffspeed"
            [JsonPropertyName("Exec")] public string Exec { get; set; } = null!; // ex.: ".buff X {player}"
            [JsonPropertyName("AdminOnly")] public bool AdminOnly { get; set; }
            [JsonPropertyName("Cost")] public ItemCost? Cost { get; set; }
        }

        public class ItemCost
        {
            [JsonPropertyName("PrefabGuid")] public int PrefabGuid { get; set; }
            [JsonPropertyName("Amount")] public int Amount { get; set; }
        }
    }
}
