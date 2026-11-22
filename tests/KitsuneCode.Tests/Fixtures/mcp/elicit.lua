local mcp = MCP.Create({ Name = "elicit-spike" })
local form = mcp:CreateElicitation("Pick a colour", function(context, request, reason) return "default:" .. reason end)
local colour = form:AddQuestion("colour", "string", "Colour", true)
colour:AddAnswer("red", "Red")
colour:AddAnswer("blue", "Blue")
form:AddQuestion("count", "integer", "How many", false)
mcp:AddTool("ask", "Asks the user a question", {}, function(context, request)
    local ok, results = form:Elicit(context, request)
    if not ok then error(results) end
    return Json.New():Encode(results)
end)
assert(mcp:Start())
while mcp:IsRunning() do Sleep(20) end
